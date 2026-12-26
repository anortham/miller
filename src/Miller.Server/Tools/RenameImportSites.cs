using System.Text;
using System.Text.RegularExpressions;
using Miller.Core.Resolution;
using Miller.Indexing;

namespace Miller.Server.Tools;

/// <summary>
/// Finds the import statements a rename must rewrite. The extractor records an import as a symbol, and in most
/// languages its name token carries no identifier row, so identifier evidence alone leaves the import naming a
/// symbol that no longer exists.
/// </summary>
internal static partial class RenameImportSites
{
    /// <param name="Proven">Tokens in imports that name the rename target.</param>
    /// <param name="Candidates">Tokens in imports that may name the target and need a review.</param>
    /// <param name="Unlocated">Why an import that may name the target has no provable token.</param>
    /// <param name="Disproven">Tokens in imports that cannot name the target, whatever the reference evidence says.</param>
    internal sealed record Result(
        IReadOnlyList<IdentifierSite> Proven,
        IReadOnlyList<IdentifierSite> Candidates,
        IReadOnlyList<string> Unlocated,
        IReadOnlyList<IdentifierSite> Disproven);

    private enum Verdict { Unrelated, Target, Unknown }

    private enum Reach { None, Possible, Certain }

    /// <param name="filesUsingTarget">Files that already hold an exact reference to the target.</param>
    /// <param name="isSettled">Whether a token is already proven to name the target or a homonym.</param>
    internal static Result Collect(
        ISymbolLookupIndex index,
        IReadOnlyList<ImportSymbolSite> imports,
        IndexedSymbol target,
        IReadOnlySet<string> filesUsingTarget,
        Func<IdentifierSite, bool> isSettled,
        Func<string, string> toAbsolute)
    {
        Definition targetDefinition = Definition.Of(index, target, toAbsolute);
        Definition[] homonyms =
        [
            .. index.FindByName(target.Name)
                .Where(symbol => symbol.SymbolId != target.SymbolId && symbol.Kind is not ("import" or "export"))
                .Select(symbol => Definition.Of(index, symbol, toAbsolute))
        ];
        var proven = new List<IdentifierSite>();
        var candidates = new List<IdentifierSite>();
        var unlocated = new List<string>();
        var disproven = new List<IdentifierSite>();
        foreach (IGrouping<string, ImportSymbolSite> file in imports.GroupBy(static import => import.FilePath))
        {
            string absolutePath = toAbsolute(file.Key);
            if (!File.Exists(absolutePath))
                continue;
            string text = Encoding.UTF8.GetString(File.ReadAllBytes(absolutePath));
            foreach (ImportSymbolSite import in file)
            {
                List<ImportToken> written = ImportStatementScanner.FindTokens(text, import, target.Name);
                ImportToken[] impossible = [.. written.Where(token => CannotName(import, token, target))];
                if (impossible.Length > 0)
                {
                    disproven.AddRange(impossible.Select(static token => token.Site));
                    written.RemoveAll(impossible.Contains);
                    if (written.Count == 0)
                        continue;
                }

                CollectPathSegments(import, written);
                if (!MayImport(import.Binding, target.Name))
                    continue;

                List<ImportToken> tokens = [.. written.Where(static token => !token.IsPathSegment)];
                ImportToken[] insideSpan =
                [
                    .. tokens.Where(token =>
                        token.Site.StartByte >= import.StartByte && token.Site.EndByte <= import.EndByte)
                ];
                IReadOnlyList<ImportToken> found = insideSpan.Length > 0 ? insideSpan : tokens;
                ImportToken[] choices = [.. found.Where(token => !isSettled(token.Site))];
                if (found.Count > 0 && choices.Length == 0)
                    continue;

                string qualifier = choices.Length > 0 ? choices[0].Qualifier : string.Empty;
                Verdict verdict = Classify(
                    import, qualifier, targetDefinition, homonyms, filesUsingTarget.Contains(import.FilePath), toAbsolute);
                if (verdict == Verdict.Unrelated || (verdict == Verdict.Unknown && NameHasAnotherBinding(import, file)))
                    continue;
                if (choices.Length != 1)
                {
                    if (choices.Length > 1 || import.Binding.ImportedName is not null)
                    {
                        unlocated.Add(
                            $"the import of '{target.Name}' at {import.FilePath}:{import.StartLine} has " +
                            $"{choices.Length} matching tokens");
                    }
                    continue;
                }

                (verdict == Verdict.Target ? proven : candidates).Add(choices[0].Site);
            }
        }

        return new Result(proven, candidates, unlocated, disproven);

        bool NameHasAnotherBinding(ImportSymbolSite import, IEnumerable<ImportSymbolSite> fileImports) =>
            IsAliased(import.Binding)
            && (homonyms.Append(targetDefinition).Any(definition => !definition.IsMember && definition.FilePath == import.FilePath)
                || fileImports.Any(other =>
                    !ReferenceEquals(other, import)
                    && string.Equals(other.Binding.LocalName, target.Name, StringComparison.Ordinal)));

        void CollectPathSegments(ImportSymbolSite import, List<ImportToken> written)
        {
            if (ImportModulePaths.UsesFileSpecifiers(import.Language)
                || import.Language == "php"
                || !TypeKinds.Contains(target.Kind))
            {
                return;
            }
            foreach (ImportToken token in written.Where(token => token.IsPathSegment && !isSettled(token.Site)))
            {
                string[] path = ImportModulePaths.Segments(token.Qualifier);
                bool inPackage = ImportModulePaths.StartsInPackage(token.Qualifier);
                if (path.Length == 0 || targetDefinition.ReachedBy(path, inPackage) != Reach.Certain)
                    continue;
                bool isShared = homonyms.Any(other => other.ReachedBy(path, inPackage) != Reach.None);
                (isShared ? candidates : proven).Add(token.Site);
            }
        }
    }

    private static readonly string[] ModuleKinds = ["namespace", "module", "package"];

    private static readonly string[] TypeKinds =
        ["class", "interface", "struct", "enum", "trait", "object", "record", "type", "protocol", "delegate", "union"];

    /// <summary>
    /// C# namespace declarations among <paramref name="sites"/>. The name lookup can tie the last part of
    /// <c>namespace App.Order</c> to the class <c>Order</c>, but a declaration never names a type.
    /// </summary>
    internal static IReadOnlyList<IdentifierSite> FindNamespaceDeclarations(
        IndexedSymbol target, IReadOnlyList<IdentifierSite> sites, Func<string, string> toAbsolute)
    {
        if (target.Language != "csharp" || ModuleKinds.Contains(target.Kind))
            return [];
        var found = new List<IdentifierSite>();
        foreach (IGrouping<string, IdentifierSite> file in sites.GroupBy(static site => site.FilePath))
        {
            string absolutePath = toAbsolute(file.Key);
            if (!File.Exists(absolutePath))
                continue;
            byte[] content = File.ReadAllBytes(absolutePath);
            foreach (IdentifierSite site in file)
            {
                if (site.StartByte < 0 || site.StartByte > content.Length)
                    continue;
                ReadOnlySpan<byte> before = content.AsSpan(0, site.StartByte);
                string line = Encoding.UTF8.GetString(before[(before.LastIndexOf((byte)'\n') + 1)..]);
                if (NamespaceDeclaration().IsMatch(line))
                    found.Add(site);
            }
        }

        return found;
    }

    [GeneratedRegex(@"^\uFEFF?\s*namespace\s+[\w.]*$", RegexOptions.CultureInvariant)]
    private static partial Regex NamespaceDeclaration();

    [GeneratedRegex(@"\bimport\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex WholeModuleImport();

    private static bool CannotName(ImportSymbolSite import, ImportToken token, IndexedSymbol target) =>
        import.Language switch
        {
            "go" => true,
            "swift" => WholeModuleImport().IsMatch(token.Prefix),
            "fsharp" => !ModuleKinds.Contains(target.Kind)
                && !token.IsPathSegment
                && !token.Prefix.Contains(" type ", StringComparison.Ordinal),
            "rust" => ImportModulePaths.StartsInStandardLibrary(token.Qualifier),
            "csharp" => target.Kind != "namespace"
                && !token.IsPathSegment
                && !token.Prefix.Contains('=')
                && !token.Prefix.Contains("static", StringComparison.Ordinal),
            _ => false,
        };

    private static bool MayImport(ImportBinding binding, string name)
    {
        if (binding.IsNamespace)
            return false;
        if (binding.IsDefault)
            return string.Equals(binding.LocalName, name, StringComparison.Ordinal);
        bool importsWholeModule = binding.Source is not null
            && string.Equals(binding.Source, binding.ImportedName ?? binding.LocalName, StringComparison.Ordinal)
            && !binding.Source.StartsWith('.');
        return !importsWholeModule
            && (!HasExplicitName(binding) || string.Equals(binding.ImportedName, name, StringComparison.Ordinal));
    }

    private static bool HasExplicitName(ImportBinding binding) =>
        binding.ImportedName is { } imported && imported.IndexOfAny(['.', '\\', ':', '{']) < 0;

    private static bool IsAliased(ImportBinding binding) =>
        HasExplicitName(binding) && !string.Equals(binding.LocalName, binding.ImportedName, StringComparison.Ordinal);

    private static Verdict Classify(
        ImportSymbolSite import,
        string qualifier,
        Definition target,
        IReadOnlyList<Definition> homonyms,
        bool fileUsesTarget,
        Func<string, string> toAbsolute)
    {
        ImportBinding binding = import.Binding;
        bool usedAsTarget = fileUsesTarget && !target.IsMember;
        if (qualifier.Length == 0 && binding.Source is { } source)
        {
            string? module = ImportModulePaths.Resolve(import.FilePath, source, import.Language, toAbsolute);
            if (binding.IsDefault && (module is not null || source.StartsWith('.')))
            {
                return target.IsMember || module != target.FilePath ? Verdict.Unrelated
                    : usedAsTarget ? Verdict.Target
                    : Verdict.Unknown;
            }
            if (module is not null)
            {
                if (target.IsExportedFrom(module))
                    return homonyms.Any(other => other.IsExportedFrom(module) && other.Kind != target.Kind)
                        ? Verdict.Unknown
                        : Verdict.Target;
                if (homonyms.Any(other => other.IsExportedFrom(module)))
                    return Verdict.Unrelated;
            }

            if (target.IsMember)
                return Verdict.Unrelated;
            if (module is not null)
            {
                return ModuleReexports.Reaches(module, target.FilePath, import.Language, toAbsolute) switch
                {
                    ModuleReexports.Outcome.NotReached => Verdict.Unrelated,
                    ModuleReexports.Outcome.Reached when usedAsTarget && !IsAliased(binding) => Verdict.Target,
                    _ => Verdict.Unknown,
                };
            }
            if (source.StartsWith('.'))
                return usedAsTarget && !IsAliased(binding) ? Verdict.Unknown : Verdict.Unrelated;
            if (ImportModulePaths.UsesFileSpecifiers(import.Language))
            {
                int targetMatch = ImportModulePaths.SharedPathLength(source, target.FilePath);
                if (homonyms.Any(other =>
                        !other.IsMember && ImportModulePaths.SharedPathLength(source, other.FilePath) > targetMatch))
                {
                    return Verdict.Unrelated;
                }
                return ImportModulePaths.MayReachThroughAlias(
                    import.FilePath, source, import.Language, target.FilePath, toAbsolute)
                    ? Verdict.Unknown
                    : Verdict.Unrelated;
            }

            qualifier = source;
        }

        string[] path = ImportModulePaths.Segments(qualifier);
        if (path.Length == 0)
            return target.IsMember || target.HasNamespace ? Verdict.Unrelated : Verdict.Unknown;
        bool startsInPackage = ImportModulePaths.StartsInPackage(qualifier);
        Reach reach = target.ReachedBy(path, startsInPackage);
        if (import.Language == "python" && reach != Reach.None && ImportModulePaths.IsPythonStandardModule(path[0]))
            reach = target.IsAtWorkspaceRoot ? Reach.Possible : Reach.None;
        bool homonymMatches = homonyms.Any(other => other.ReachedBy(path, startsInPackage) != Reach.None);
        bool importsItsOwnFile = import.FilePath == target.FilePath && !startsInPackage && !target.HasNamespace;
        if (importsItsOwnFile)
            return Verdict.Unrelated;
        if (reach == Reach.None)
        {
            return !homonymMatches && usedAsTarget && HasExplicitName(binding) ? Verdict.Unknown : Verdict.Unrelated;
        }
        if (homonymMatches || reach == Reach.Possible)
            return Verdict.Unknown;
        bool isConclusive = path.Length > 1
            || fileUsesTarget
            || startsInPackage
            || target.HasNamespace
            || ImportModulePaths.Directory(import.FilePath) == ImportModulePaths.Directory(target.FilePath);
        return isConclusive ? Verdict.Target : Verdict.Unknown;
    }

    /// <summary>A definition with the names by which an import can reach it.</summary>
    private sealed record Definition(
        string FilePath,
        string Kind,
        bool IsMember,
        IReadOnlyList<string[]> ModuleKeys,
        IReadOnlyList<string[]> NamespaceKeys,
        IReadOnlySet<int> SourceRootDepths)
    {
        private static readonly string[] SourceRoots = ["src", "java", "kotlin", "scala", "python"];

        public bool HasNamespace => NamespaceKeys.Count > 0;

        public bool IsAtWorkspaceRoot => !FilePath.Contains('/');

        public static Definition Of(ISymbolLookupIndex index, IndexedSymbol symbol, Func<string, string> toAbsolute)
        {
            var containers = new List<string>();
            bool isMember = false;
            bool inNamespace = false;
            string? parentId = symbol.ParentId;
            for (int depth = 0; parentId is not null && depth < 32; depth++)
            {
                if (index.FindBySymbolId(parentId) is not { } parent)
                    break;
                bool isModule = ModuleKinds.Contains(parent.Kind);
                isMember |= !isModule;
                inNamespace |= isModule;
                containers.InsertRange(0, ImportModulePaths.Segments(parent.Name));
                parentId = parent.ParentId;
            }

            string[] directory = ImportModulePaths.Segments(ImportModulePaths.Directory(symbol.FilePath), '/');
            string stem = Path.GetFileNameWithoutExtension(symbol.FilePath);
            string[] file = stem is "index" or "__init__" or "mod" or "lib" or "main" ? directory : [.. directory, stem];
            string[][] namespaces = inNamespace
                ? [[.. containers]]
                :
                [
                    .. index.FindByFilePath(symbol.FilePath)
                        .Where(static candidate => candidate is { Kind: "namespace", ParentId: null })
                        .Select(candidate => (string[])[.. ImportModulePaths.Segments(candidate.Name), .. containers])
                ];
            return new Definition(
                symbol.FilePath,
                symbol.Kind,
                isMember,
                [[.. file, .. containers], [.. directory, .. containers]],
                namespaces,
                Enumerable.Range(1, directory.Length)
                    .Where(depth => SourceRoots.Contains(directory[depth - 1])
                        && !File.Exists(toAbsolute(string.Join('/', directory[..depth]) + "/__init__.py")))
                    .ToHashSet());
        }

        public bool IsExportedFrom(string module) => !IsMember && string.Equals(FilePath, module, StringComparison.Ordinal);

        /// <summary>
        /// Whether <paramref name="path"/> names the scope that holds this definition. A declared namespace must match
        /// in full. A path that matches only the end of the file's path is certain when the rest is a source root;
        /// otherwise it can also name an installed module, such as <c>logging.handlers</c> for
        /// <c>app/logging/handlers.py</c>.
        /// </summary>
        public Reach ReachedBy(string[] path, bool startsInPackage)
        {
            if (HasNamespace)
                return NamespaceKeys.Any(key => key.SequenceEqual(path, StringComparer.Ordinal)) ? Reach.Certain : Reach.None;

            var reach = Reach.None;
            foreach (string[] key in ModuleKeys)
            {
                int rest = key.Length - path.Length;
                if (rest < 0 || !key.AsSpan(rest).SequenceEqual(path, StringComparer.Ordinal))
                    continue;
                if (rest == 0 || startsInPackage || SourceRootDepths.Contains(rest))
                    return Reach.Certain;
                reach = Reach.Possible;
            }

            return reach;
        }
    }
}

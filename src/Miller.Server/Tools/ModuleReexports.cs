using System.Text.RegularExpressions;

namespace Miller.Server.Tools;

/// <summary>
/// Follows the re-exports of an index file or a package <c>__init__</c>, so an import from it can be tied to the
/// file that defines the name.
/// </summary>
internal static partial class ModuleReexports
{
    private const int MaxFiles = 200;

    internal enum Outcome
    {
        /// <summary>No re-export leads to the file.</summary>
        NotReached,

        /// <summary>A re-export has a source that cannot be resolved, and it may lead to the file.</summary>
        Possible,

        /// <summary>The module passes on something from the file.</summary>
        Reached,
    }

    internal static Outcome Reaches(
        string module, string targetPath, string language, Func<string, string> toAbsolute)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal) { module };
        var pending = new Queue<string>([module]);
        var outcome = Outcome.NotReached;
        while (pending.TryDequeue(out string? current))
        {
            foreach (string source in Sources(toAbsolute(current), language))
            {
                string? next = ImportModulePaths.Resolve(current, source, language, toAbsolute);
                if (next == targetPath)
                    return Outcome.Reached;
                if (next is null)
                {
                    if (MayBeInWorkspace(current, source, language, targetPath, toAbsolute))
                        outcome = Outcome.Possible;
                }
                else if (seen.Add(next))
                {
                    if (seen.Count > MaxFiles)
                        return Outcome.Possible;
                    pending.Enqueue(next);
                }
            }
        }

        return outcome;
    }

    private static bool MayBeInWorkspace(
        string importingPath, string source, string language, string targetPath, Func<string, string> toAbsolute) =>
        source.StartsWith('.')
        || (language == "python"
            ? ImportModulePaths.Segments(source, '.') is [.., var module]
                && module == Path.GetFileNameWithoutExtension(targetPath)
            : ImportModulePaths.MayReachThroughAlias(importingPath, source, language, targetPath, toAbsolute));

    private static IEnumerable<string> Sources(string absolutePath, string language)
    {
        if (!File.Exists(absolutePath))
            return [];
        string text = File.ReadAllText(absolutePath);
        return (language == "python" ? PythonSource() : ScriptSource()).Matches(text)
            .Select(static match => match.Groups["source"].Value)
            .Distinct(StringComparer.Ordinal);
    }

    [GeneratedRegex("""(?:\bfrom|\brequire\s*\(|\bimport\s*\()\s*["'](?<source>[^"'\r\n]+)["']""", RegexOptions.CultureInvariant)]
    private static partial Regex ScriptSource();

    [GeneratedRegex(@"^[ \t]*from[ \t]+(?<source>[.\w]+)[ \t]+import\b", RegexOptions.CultureInvariant | RegexOptions.Multiline)]
    private static partial Regex PythonSource();
}

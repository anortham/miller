using Miller.Core.Search;

namespace Miller.Server.Tools;

internal sealed class ToolSearchFilters
{
    private readonly GlobMatcher[] _filePatterns;
    private readonly HashSet<string>? _languages;

    private ToolSearchFilters(GlobMatcher[] filePatterns, HashSet<string>? languages, string? scopeDescription)
    {
        _filePatterns = filePatterns;
        _languages = languages;
        ScopeDescription = scopeDescription ?? "the requested scope";
    }

    public bool HasAny => _filePatterns.Length > 0 || _languages is not null;

    public string ScopeDescription { get; }

    public static ToolSearchFilters Parse(string? filePattern, string? language)
    {
        string[] filePatternParts = string.IsNullOrWhiteSpace(filePattern)
            ? Array.Empty<string>()
            : filePattern
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(static pattern => pattern.Length > 0)
                .ToArray();
        GlobMatcher[] filePatterns = filePatternParts
            .Select(static pattern => new GlobMatcher(pattern))
            .ToArray();

        HashSet<string>? languages = null;
        var languageParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(language))
        {
            languages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string part in language.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (part.Length > 0)
                {
                    languages.Add(part);
                    languageParts.Add(part);
                }
            }
            if (languages.Count == 0)
                languages = null;
        }

        var scopeParts = new List<string>(capacity: 2);
        if (filePatternParts.Length > 0)
            scopeParts.Add("file_pattern=" + string.Join(",", filePatternParts));
        if (languageParts.Count > 0)
            scopeParts.Add("language=" + string.Join(",", languageParts));

        return new ToolSearchFilters(
            filePatterns,
            languages,
            scopeParts.Count == 0 ? null : string.Join(", ", scopeParts));
    }

    public bool Allows(string path, string language)
    {
        if (_filePatterns.Length > 0 && !_filePatterns.Any(pattern => pattern.IsMatch(path)))
            return false;
        if (_languages is not null && !_languages.Contains(language))
            return false;
        return true;
    }

    public string? NestedFilePatternHint(IEnumerable<string> outsideScopePaths)
    {
        foreach (GlobMatcher pattern in _filePatterns)
        {
            if (!pattern.CanSuggestNestedPrefix)
                continue;

            string nestedPattern = "**/" + pattern.Pattern;
            var nestedMatcher = new GlobMatcher(nestedPattern);
            foreach (string path in outsideScopePaths)
            {
                if (pattern.IsMatch(path) || !nestedMatcher.IsMatch(path))
                    continue;

                return "Hint: file_pattern values match repo-relative paths; "
                       + $"for nested paths like {path}, try file_pattern={nestedPattern}.";
            }
        }

        return null;
    }

    private sealed class GlobMatcher
    {
        private readonly PathGlob _glob;
        private readonly bool _containsSlash;

        public GlobMatcher(string pattern)
        {
            string normalized = NormalizePath(pattern);
            Pattern = normalized;
            _containsSlash = normalized.Contains('/', StringComparison.Ordinal);
            _glob = new PathGlob(normalized);
        }

        public string Pattern { get; }

        public bool CanSuggestNestedPrefix =>
            _containsSlash
            && !Pattern.StartsWith("**/", StringComparison.Ordinal)
            && !Pattern.StartsWith("/", StringComparison.Ordinal);

        public bool IsMatch(string path)
        {
            string normalized = NormalizePath(path);
            if (_glob.IsMatch(normalized))
                return true;
            if (_containsSlash)
                return false;

            int lastSlash = normalized.LastIndexOf('/');
            if (lastSlash < 0)
                return false;
            string basename = lastSlash >= 0 ? normalized[(lastSlash + 1)..] : normalized;
            return _glob.IsMatch(basename);
        }

        private static string NormalizePath(string path) => path.Replace('\\', '/').Trim();
    }
}

using Miller.Core.Search;

namespace Miller.Indexing;

/// <summary>
/// Workspace-relative path glob matching aligned with <c>ToolSearchFilters</c> semantics.
/// </summary>
internal static class PatternPathGlobMatcher
{
    public static Func<string, bool> Compile(string? pathGlob)
    {
        if (string.IsNullOrWhiteSpace(pathGlob))
            return static _ => true;

        string normalized = pathGlob.Replace('\\', '/').Trim();
        var matcher = new GlobMatcher(normalized);
        return matcher.IsMatch;
    }

    private sealed class GlobMatcher
    {
        private readonly PathGlob _glob;
        private readonly bool _containsSlash;

        public GlobMatcher(string pattern)
        {
            string normalized = NormalizePath(pattern);
            _containsSlash = normalized.Contains('/', StringComparison.Ordinal);
            _glob = new PathGlob(normalized);
        }

        public bool IsMatch(string path)
        {
            string normalized = NormalizePath(path);
            if (_glob.IsMatch(normalized))
                return true;
            if (_containsSlash)
                return false;

            int lastSlash = normalized.LastIndexOf('/');
            string basename = lastSlash >= 0 ? normalized[(lastSlash + 1)..] : normalized;
            return _glob.IsMatch(basename);
        }

        private static string NormalizePath(string path) => path.Replace('\\', '/').Trim();
    }
}

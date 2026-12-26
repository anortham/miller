namespace Miller.Core.Search;

/// <summary>
/// One path glob: <c>*</c> and <c>?</c> stay inside a path segment, <c>**</c> crosses segments, and every other
/// character is literal. Match time is bounded by pattern length times path length, so repeated stars from a
/// tool argument or an ignore file cannot stall a caller.
/// </summary>
public sealed class PathGlob
{
    private readonly Token[] _tokens;
    private readonly string _literalPrefix;

    public PathGlob(string pattern)
    {
        ArgumentNullException.ThrowIfNull(pattern);
        int firstWildcard = pattern.AsSpan().IndexOfAny('*', '?');
        _literalPrefix = firstWildcard < 0 ? pattern : pattern[..firstWildcard];
        _tokens = Compile(pattern.AsSpan(_literalPrefix.Length));
    }

    /// <summary>Whether the whole of <paramref name="path"/> matches the pattern.</summary>
    public bool IsMatch(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        return path.StartsWith(_literalPrefix, StringComparison.Ordinal)
            && MatchesTokens(path.AsSpan(_literalPrefix.Length));
    }

    private bool MatchesTokens(ReadOnlySpan<char> path)
    {
        if (_tokens.Length == 0)
            return path.IsEmpty;

        Span<bool> previous = path.Length <= 512
            ? stackalloc bool[path.Length + 1]
            : new bool[path.Length + 1];
        Span<bool> current = path.Length <= 512
            ? stackalloc bool[path.Length + 1]
            : new bool[path.Length + 1];
        previous.Clear();
        previous[0] = true;

        foreach (Token token in _tokens)
        {
            current[0] = (token.Kind is TokenKind.Star or TokenKind.GlobStar) && previous[0];
            for (int i = 1; i <= path.Length; i++)
            {
                char value = path[i - 1];
                current[i] = token.Kind switch
                {
                    TokenKind.Literal => previous[i - 1] && token.Character == value,
                    TokenKind.Question => previous[i - 1] && value != '/',
                    TokenKind.Star => previous[i] || (value != '/' && current[i - 1]),
                    TokenKind.GlobStar => previous[i] || current[i - 1],
                    _ => false,
                };
            }

            Span<bool> swap = previous;
            previous = current;
            current = swap;
        }

        return previous[path.Length];
    }

    private static Token[] Compile(ReadOnlySpan<char> pattern)
    {
        var tokens = new List<Token>(pattern.Length);
        for (int i = 0; i < pattern.Length; i++)
        {
            char value = pattern[i];
            if (value == '*')
            {
                bool globstar = i + 1 < pattern.Length && pattern[i + 1] == '*';
                tokens.Add(new Token(globstar ? TokenKind.GlobStar : TokenKind.Star));
                if (globstar)
                    i++;
            }
            else if (value == '?')
            {
                tokens.Add(new Token(TokenKind.Question));
            }
            else
            {
                tokens.Add(new Token(TokenKind.Literal, value));
            }
        }

        return [.. tokens];
    }

    private enum TokenKind
    {
        Literal,
        Question,
        Star,
        GlobStar,
    }

    private readonly record struct Token(TokenKind Kind, char Character = '\0');
}

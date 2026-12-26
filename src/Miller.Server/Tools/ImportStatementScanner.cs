using System.Text;
using Miller.Indexing;

namespace Miller.Server.Tools;

/// <param name="Site">The imported name's token.</param>
/// <param name="Qualifier">The path written before the name, such as <c>crate::a</c>. Empty when there is none.</param>
/// <param name="IsPathSegment">Whether the statement imports something inside the name instead of the name itself.</param>
/// <param name="Prefix">The statement text before the token, without comments.</param>
internal readonly record struct ImportToken(
    IdentifierSite Site, string Qualifier, bool IsPathSegment, string Prefix);

/// <summary>
/// Finds where an import statement writes a name. Tokens inside strings and comments and local aliases do not
/// refer to the imported symbol, even when they are spelled the same.
/// </summary>
internal static class ImportStatementScanner
{
    private static readonly string[] HashCommentLanguages =
        ["python", "ruby", "php", "elixir", "gdscript", "powershell", "r", "perl", "bash", "qml"];

    internal static List<ImportToken> FindTokens(string source, ImportSymbolSite import, string name)
    {
        var tokens = new List<ImportToken>();
        (int start, int end) = LineRange(source, import.StartLine, import.EndLine);
        string text = BlankComments(source, start, end, HashCommentLanguages.Contains(import.Language));
        var groups = new Stack<string>();
        var path = new StringBuilder();
        int line = import.StartLine;
        for (int i = start; i < end;)
        {
            char current = text[i];
            if (current is '"' or '\'' or '`')
            {
                i = SkipString(text, i, end);
                path.Clear();
                continue;
            }

            if (IsIdentifierPart(current))
            {
                int wordEnd = i;
                while (wordEnd < end && IsIdentifierPart(text[wordEnd]))
                    wordEnd++;
                ReadOnlySpan<char> word = text.AsSpan(i, wordEnd - i);
                if (word.SequenceEqual(name) && !IsLocalName(text, start, i, wordEnd, end))
                {
                    int startByte = Encoding.UTF8.GetByteCount(source.AsSpan(0, i));
                    tokens.Add(new ImportToken(
                        new IdentifierSite(
                            import.FilePath, startByte, startByte + Encoding.UTF8.GetByteCount(name), line),
                        string.Concat(groups.Reverse()) + path,
                        IsPathSegment(text.AsSpan(wordEnd, end - wordEnd)),
                        text[start..i]));
                }

                path.Append(word);
                i = wordEnd;
                continue;
            }

            switch (current)
            {
                case '.' or '\\' or ':':
                    path.Append(current);
                    break;
                case '{':
                    groups.Push(EndsWithSeparator(path) ? path.ToString() : string.Empty);
                    path.Clear();
                    break;
                case '}':
                    groups.TryPop(out _);
                    path.Clear();
                    break;
                default:
                    if (current == '\n')
                        line++;
                    if (!char.IsWhiteSpace(current) || !EndsWithSeparator(path))
                        path.Clear();
                    break;
            }

            i++;
        }

        return tokens;
    }

    private static bool IsLocalName(string text, int start, int tokenStart, int tokenEnd, int end)
    {
        ReadOnlySpan<char> before = text.AsSpan(start, tokenStart - start).TrimEnd();
        ReadOnlySpan<char> after = text.AsSpan(tokenEnd, end - tokenEnd).TrimStart();
        bool isAliasDeclaration = after.StartsWith("=") && !after.StartsWith("=>");
        bool isAlias = before.EndsWith("=>")
            || EndsWithWord(before, "as")
            || (before.EndsWith(":") && !before.EndsWith("::"));
        return isAliasDeclaration || isAlias || StartsWithWord(after, "import");
    }

    private static bool IsPathSegment(ReadOnlySpan<char> after)
    {
        after = after.TrimStart();
        return after.StartsWith(".") || after.StartsWith("\\")
            || (after.StartsWith("::") && !GroupImportsItsOwner(after[2..].TrimStart()));
    }

    private static bool GroupImportsItsOwner(ReadOnlySpan<char> group)
    {
        int depth = 0;
        for (int i = 0; i < group.Length; i++)
        {
            if (group[i] == '{')
                depth++;
            else if (group[i] == '}')
                depth--;
            if (depth == 0)
                return false;
            if (depth == 1 && group[i] is '{' or ',' && StartsWithWord(group[(i + 1)..].TrimStart(), "self"))
                return true;
        }

        return false;
    }

    private static string BlankComments(string source, int start, int end, bool hashComments)
    {
        char[] text = source.ToCharArray();
        for (int i = start; i < end;)
        {
            if (text[i] is '"' or '\'' or '`')
            {
                i = SkipString(source, i, end);
                continue;
            }

            bool block = text[i] == '/' && i + 1 < end && text[i + 1] == '*';
            bool line = (hashComments && text[i] == '#') || (text[i] == '/' && i + 1 < end && text[i + 1] == '/');
            if (!block && !line)
            {
                i++;
                continue;
            }

            int close = block
                ? source.IndexOf("*/", i + 2, StringComparison.Ordinal)
                : source.IndexOf('\n', i);
            int commentEnd = close < 0 ? end : Math.Min(end, block ? close + 2 : close);
            for (; i < commentEnd; i++)
            {
                if (text[i] is not ('\n' or '\r'))
                    text[i] = ' ';
            }
        }

        return new string(text);
    }

    private static (int Start, int End) LineRange(string text, int startLine, int endLine)
    {
        int start = 0;
        for (int line = 1; line < startLine; line++)
        {
            int newline = text.IndexOf('\n', start);
            if (newline < 0)
                return (text.Length, text.Length);
            start = newline + 1;
        }

        int end = start;
        for (int line = startLine; line <= endLine && end < text.Length; line++)
        {
            int newline = text.IndexOf('\n', end);
            end = newline < 0 ? text.Length : newline + 1;
        }

        return (start, end);
    }

    private static int SkipString(string text, int start, int end)
    {
        for (int i = start + 1; i < end && text[i] != '\n'; i++)
        {
            if (text[i] == '\\')
                i++;
            else if (text[i] == text[start])
                return i + 1;
        }

        return start + 1;
    }

    private static bool EndsWithSeparator(StringBuilder path) => path.Length > 0 && path[^1] is '.' or '\\' or ':';

    private static bool EndsWithWord(ReadOnlySpan<char> text, string word) =>
        text.EndsWith(word, StringComparison.Ordinal)
        && (text.Length == word.Length || !IsIdentifierPart(text[^(word.Length + 1)]));

    private static bool StartsWithWord(ReadOnlySpan<char> text, string word) =>
        text.StartsWith(word, StringComparison.Ordinal)
        && (text.Length == word.Length || !IsIdentifierPart(text[word.Length]));

    private static bool IsIdentifierPart(char value) => char.IsLetterOrDigit(value) || value is '_' or '$';
}

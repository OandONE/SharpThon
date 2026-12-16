using System.Text.RegularExpressions;

namespace Sharpton.Core;

/// <summary>
/// Locates Python-style module, function, class and interface docstrings.
/// Returned line numbers are zero-based and include every line of a multiline
/// docstring. The scanner deliberately recognizes only the first statement in
/// a documentation scope, so ordinary triple-quoted string expressions remain.
/// </summary>
public static class SharpThonDocstringScanner
{
    private sealed class Scope
    {
        public required int HeaderIndent { get; init; }
        public required int BodyBraceDepth { get; init; }
        public required bool UsesIndentation { get; init; }
        public bool DocstringPending { get; set; } = true;
    }

    public static HashSet<int> FindDocstringLineNumbers(string source)
    {
        var lines = (source ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var result = new HashSet<int>();
        var scopes = new Stack<Scope>();
        var braceDepth = 0;
        var moduleDocstringPending = true;

        for (var index = 0; index < lines.Length; index++)
        {
            var raw = lines[index];
            var trimmed = raw.Trim();
            if (trimmed.Length == 0 || IsCommentOnlyLine(trimmed))
                continue;

            var indent = GetIndentationWidth(raw);
            while (scopes.Count > 0)
            {
                var current = scopes.Peek();
                var scopeEnded = current.UsesIndentation
                    ? indent <= current.HeaderIndent
                    : braceDepth < current.BodyBraceDepth;
                if (!scopeEnded)
                    break;
                scopes.Pop();
            }

            var hasActiveScope = scopes.Count > 0;
            var isFirstModuleStatement =
                !hasActiveScope &&
                moduleDocstringPending &&
                indent == 0 &&
                braceDepth == 0;

            if (hasActiveScope && scopes.Peek().DocstringPending)
            {
                scopes.Peek().DocstringPending = false;
                if (TryConsumeDocstring(lines, index, result, out var endLine))
                {
                    index = endLine;
                    continue;
                }
            }
            else if (isFirstModuleStatement)
            {
                moduleDocstringPending = false;
                if (TryConsumeDocstring(lines, index, result, out var endLine))
                {
                    index = endLine;
                    continue;
                }
            }
            else if (!hasActiveScope && indent == 0 && braceDepth == 0)
            {
                moduleDocstringPending = false;
            }

            var isDeclarationHeader = Regex.IsMatch(
                trimmed,
                @"^(?:(?:public|private|protected|static|abstract|sealed|partial|async)\s+)*(?:def|class|interface)\b");

            if (isDeclarationHeader)
            {
                var opensBrace = CountBracesOutsideStrings(raw, '{') >
                                 CountBracesOutsideStrings(raw, '}');
                var offSide = trimmed.EndsWith(':') && !opensBrace;
                var nextBraceDepth = braceDepth +
                                     CountBracesOutsideStrings(raw, '{') -
                                     CountBracesOutsideStrings(raw, '}');

                if (offSide || opensBrace)
                {
                    scopes.Push(new Scope
                    {
                        HeaderIndent = indent,
                        BodyBraceDepth = nextBraceDepth,
                        UsesIndentation = offSide
                    });
                }
            }

            braceDepth += CountBracesOutsideStrings(raw, '{') -
                          CountBracesOutsideStrings(raw, '}');
            if (braceDepth < 0)
                braceDepth = 0;
        }

        return result;
    }

    private static bool TryConsumeDocstring(
        IReadOnlyList<string> lines,
        int startLine,
        HashSet<int> result,
        out int endLine)
    {
        endLine = startLine;
        var trimmed = lines[startLine].TrimStart();
        var delimiter = trimmed.StartsWith("\"\"\"", StringComparison.Ordinal)
            ? "\"\"\""
            : trimmed.StartsWith("'''", StringComparison.Ordinal) ? "'''" : null;
        if (delimiter is null)
            return false;

        result.Add(startLine);
        if (FindDelimiter(trimmed, delimiter, 3) >= 0)
            return true;

        for (var index = startLine + 1; index < lines.Count; index++)
        {
            result.Add(index);
            endLine = index;
            if (FindDelimiter(lines[index], delimiter, 0) >= 0)
                break;
        }

        return true;
    }

    private static int FindDelimiter(string text, string delimiter, int start)
    {
        for (var index = start; index <= text.Length - delimiter.Length; index++)
        {
            if (string.CompareOrdinal(text, index, delimiter, 0, delimiter.Length) != 0)
                continue;

            var backslashes = 0;
            for (var previous = index - 1; previous >= 0 && text[previous] == '\\'; previous--)
                backslashes++;
            if (backslashes % 2 == 0)
                return index;
        }

        return -1;
    }

    private static bool IsCommentOnlyLine(string trimmed) =>
        trimmed.StartsWith('#') ||
        trimmed.StartsWith("//", StringComparison.Ordinal) ||
        trimmed.StartsWith("/*", StringComparison.Ordinal) ||
        trimmed.StartsWith('*');

    private static int GetIndentationWidth(string line)
    {
        var width = 0;
        foreach (var character in line)
        {
            if (character == ' ')
                width++;
            else if (character == '\t')
                width += 4;
            else
                break;
        }

        return width;
    }

    private static int CountBracesOutsideStrings(string line, char brace)
    {
        var count = 0;
        var quote = '\0';
        var escaped = false;

        for (var index = 0; index < line.Length; index++)
        {
            var current = line[index];
            if (quote != '\0')
            {
                if (escaped)
                    escaped = false;
                else if (current == '\\')
                    escaped = true;
                else if (current == quote)
                    quote = '\0';
                continue;
            }

            if (current is '"' or '\'')
            {
                quote = current;
                continue;
            }

            if (current == '#' || (current == '/' && index + 1 < line.Length && line[index + 1] == '/'))
                break;

            if (current == brace)
                count++;
        }

        return count;
    }
}

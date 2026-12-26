namespace RefTrace.Build;

internal enum CSharpTokenKind { Identifier, Literal, Punctuation }

// Value is the text of a string literal whose value is known without evaluating code: a regular, verbatim or raw
// string without holes. It is null for any other token.
internal readonly record struct CSharpToken(CSharpTokenKind Kind, int Start, int End, int Line, string Text, string? Value)
{
    public bool Is(char punctuation) => Kind == CSharpTokenKind.Punctuation && Text.Length == 1 && Text[0] == punctuation;
    public bool IsWord(string word) => Kind == CSharpTokenKind.Identifier && Text == word;
}

// A comment or a preprocessor directive: Text is the whole of it, Line the line it starts on.
internal readonly record struct CSharpTrivia(int Start, int End, int Line, string Text);

// A C# file read as far as its suppressions need: comments, preprocessor directives and literals are told apart
// from code, so that `#pragma` in a string or `[SuppressMessage]` in a comment is no suppression. It does not
// parse C#; tokens are identifiers, literals and single characters of punctuation. Lines count from 1.
internal sealed class CSharpText
{
    private readonly List<int> _lineStarts = [0];

    public CSharpText(string text)
    {
        Text = text;
        for (var index = 0; index < text.Length; index++)
            if (text[index] == '\n' || (text[index] == '\r' && (index + 1 == text.Length || text[index + 1] != '\n')))
                _lineStarts.Add(index + 1);
        var position = text.Length > 0 && text[0] == '\uFEFF' ? 1 : 0;
        var lineStart = true;
        while (position < text.Length)
        {
            var character = text[position];
            if (character is '\n' or '\r')
            {
                position++;
                lineStart = true;
                continue;
            }
            if (char.IsWhiteSpace(character))
            {
                position++;
                continue;
            }
            if (character == '#' && lineStart)
            {
                var end = LineEnd(position);
                Directives.Add(new(position, end, LineOf(position), text[position..end]));
                position = end;
                continue;
            }
            lineStart = false;
            position = Next(position, Tokens);
        }
    }

    public string Text { get; }
    public List<CSharpToken> Tokens { get; } = [];
    public List<CSharpTrivia> Comments { get; } = [];
    public List<CSharpTrivia> Directives { get; } = [];
    public int LineCount => _lineStarts.Count;

    public int LineOf(int offset)
    {
        var found = _lineStarts.BinarySearch(offset);
        return (found >= 0 ? found : ~found - 1) + 1;
    }

    // The text of a line without its line break.
    public string Line(int line)
    {
        if (line < 1 || line > _lineStarts.Count) return "";
        var start = _lineStarts[line - 1];
        return Text[start..LineEnd(start)];
    }

    private int LineEnd(int position)
    {
        var end = Text.IndexOfAny(['\r', '\n'], position);
        return end < 0 ? Text.Length : end;
    }

    // Reads the token or comment at position, adds a token to tokens, and returns where the next one starts.
    private int Next(int position, List<CSharpToken>? tokens)
    {
        var text = Text;
        var character = text[position];
        var next = position + 1 < text.Length ? text[position + 1] : '\0';
        if (character == '/' && next == '/')
        {
            var end = LineEnd(position);
            Comments.Add(new(position, end, LineOf(position), text[position..end]));
            return end;
        }
        if (character == '/' && next == '*')
        {
            var close = text.IndexOf("*/", position + 2, StringComparison.Ordinal);
            var end = close < 0 ? text.Length : close + 2;
            Comments.Add(new(position, end, LineOf(position), text[position..end]));
            return end;
        }
        if (character is '$' or '@' or '"')
        {
            var quote = position;
            var dollars = 0;
            var verbatim = false;
            while (quote < text.Length && text[quote] == '$') { dollars++; quote++; }
            if (quote < text.Length && text[quote] == '@')
            {
                verbatim = true;
                quote++;
                while (quote < text.Length && text[quote] == '$') { dollars++; quote++; }
            }
            if (quote < text.Length && text[quote] == '"')
            {
                var (end, value) = String(quote, dollars, verbatim);
                // A UTF-8 literal ends with u8.
                if (end + 1 < text.Length && text[end] is 'u' or 'U' && text[end + 1] == '8') end += 2;
                tokens?.Add(new(CSharpTokenKind.Literal, position, end, LineOf(position), text[position..end], value));
                return end;
            }
        }
        if (character == '\'')
        {
            var end = position + 1;
            if (end < text.Length && text[end] == '\\') end += 2;
            else end++;
            while (end < text.Length && text[end] != '\'' && text[end] is not ('\r' or '\n')) end++;
            if (end < text.Length && text[end] == '\'') end++;
            end = Math.Min(end, text.Length);
            tokens?.Add(new(CSharpTokenKind.Literal, position, end, LineOf(position), text[position..end], null));
            return end;
        }
        if (char.IsLetter(character) || character == '_' || (character == '@' && (char.IsLetter(next) || next == '_')))
        {
            var start = character == '@' ? position + 1 : position;
            var end = start + 1;
            while (end < text.Length && (char.IsLetterOrDigit(text[end]) || text[end] == '_')) end++;
            tokens?.Add(new(CSharpTokenKind.Identifier, position, end, LineOf(position), text[start..end], null));
            return end;
        }
        if (char.IsDigit(character))
        {
            var end = position + 1;
            while (end < text.Length && (char.IsLetterOrDigit(text[end]) || text[end] == '_'
                || (text[end] == '.' && end + 1 < text.Length && char.IsDigit(text[end + 1])))) end++;
            tokens?.Add(new(CSharpTokenKind.Literal, position, end, LineOf(position), text[position..end], null));
            return end;
        }
        tokens?.Add(new(CSharpTokenKind.Punctuation, position, position + 1, LineOf(position), text[position..(position + 1)], null));
        return position + 1;
    }

    // A string literal whose opening quote is at quote; returns the offset after it and its value when it has no holes.
    private (int End, string? Value) String(int quote, int dollars, bool verbatim)
    {
        var text = Text;
        var quotes = 0;
        while (quote + quotes < text.Length && text[quote + quotes] == '"') quotes++;
        if (quotes >= 3 && !verbatim) return Raw(quote, quotes, dollars);
        System.Text.StringBuilder value = new();
        var holes = false;
        var position = quote + 1;
        while (position < text.Length)
        {
            var character = text[position];
            if (character == '"')
            {
                if (verbatim && position + 1 < text.Length && text[position + 1] == '"')
                {
                    value.Append('"');
                    position += 2;
                    continue;
                }
                return (position + 1, holes ? null : value.ToString());
            }
            if (!verbatim && character == '\\' && position + 1 < text.Length)
            {
                var kind = text[position + 1];
                if (kind is 'u' or 'U' or 'x')
                {
                    if (TryDecodeHexEscape(text, position + 2, kind, out var decoded, out var nextPosition))
                    {
                        value.Append(decoded);
                        position = nextPosition;
                        continue;
                    }
                    holes = true;
                }
                else
                    value.Append(Escaped(kind));
                position += 2;
                continue;
            }
            if (!verbatim && character is '\r' or '\n') return (position, null);
            if (dollars > 0 && character == '{')
            {
                if (position + 1 < text.Length && text[position + 1] == '{')
                {
                    value.Append('{');
                    position += 2;
                    continue;
                }
                holes = true;
                position = Hole(position + 1, 1, verbatim, raw: false);
                continue;
            }
            if (dollars > 0 && character == '}' && position + 1 < text.Length && text[position + 1] == '}') position++;
            value.Append(character);
            position++;
        }
        return (text.Length, null);
    }

    private static char Escaped(char character) => character switch
    {
        'n' => '\n', 'r' => '\r', 't' => '\t', '0' => '\0', 'a' => '\a', 'b' => '\b', 'f' => '\f', 'v' => '\v', 'e' => '\u001b',
        _ => character
    };

    private static bool TryDecodeHexEscape(string text, int start, char kind, out string decoded, out int nextPosition)
    {
        decoded = "";
        nextPosition = start;
        var maxDigits = kind switch { 'u' => 4, 'U' => 8, _ => 4 };
        var required = kind == 'x' ? 1 : maxDigits;
        var end = start;
        while (end < text.Length && end - start < maxDigits && Uri.IsHexDigit(text[end])) end++;
        if (end - start < required) return false;
        if (!int.TryParse(text.AsSpan(start, end - start), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out var codePoint))
            return false;
        if (kind == 'U')
        {
            if (codePoint is < 0 or > 0x10FFFF or (>= 0xD800 and <= 0xDFFF)) return false;
            decoded = char.ConvertFromUtf32(codePoint);
        }
        else decoded = ((char)codePoint).ToString();
        nextPosition = end;
        return true;
    }

    // A raw string literal of quotes quotes; holes open with dollars braces.
    private (int End, string? Value) Raw(int quote, int quotes, int dollars)
    {
        var text = Text;
        var position = quote + quotes;
        var holes = false;
        while (position < text.Length)
        {
            if (text[position] == '"')
            {
                var run = 0;
                while (position + run < text.Length && text[position + run] == '"') run++;
                if (run >= quotes)
                {
                    var end = position + run;
                    return (end, holes ? null : RawValue(text[(quote + quotes)..(end - quotes)]));
                }
                position += run;
                continue;
            }
            if (dollars > 0 && text[position] == '{')
            {
                var run = 0;
                while (position + run < text.Length && text[position + run] == '{') run++;
                if (run >= dollars)
                {
                    holes = true;
                    position = Hole(position + run, dollars, verbatim: false, raw: true);
                    continue;
                }
                position += run;
                continue;
            }
            position++;
        }
        return (text.Length, null);
    }

    // A raw string's content without its first and last line when it spans lines, and without their indentation.
    private static string RawValue(string content)
    {
        var lines = content.ReplaceLineEndings("\n").Split('\n');
        if (lines.Length < 2) return content;
        var indentation = lines[^1].Length - lines[^1].TrimStart().Length;
        return string.Join('\n', lines[1..^1].Select(line => line.Length >= indentation ? line[indentation..] : line.TrimStart()));
    }

    // The code of an interpolation hole, from position to after the closers that end it at depth 0.
    // After an unnested ':' (not '::'), the remainder until the closing brace(s) is a literal format string.
    private int Hole(int position, int closers, bool verbatim, bool raw)
    {
        var depth = 0;
        var format = false;
        while (position < Text.Length)
        {
            var character = Text[position];
            if (format)
            {
                if (character == '}')
                {
                    var run = 0;
                    while (position + run < Text.Length && run < closers && Text[position + run] == '}') run++;
                    if (run >= closers) return position + run;
                    position += run;
                    continue;
                }
                if (!raw)
                {
                    if (!verbatim && character == '\\' && position + 1 < Text.Length) { position += 2; continue; }
                    if (!verbatim && character is '\r' or '\n') return position;
                    if (verbatim && character == '"' && position + 1 < Text.Length && Text[position + 1] == '"') { position += 2; continue; }
                    if (character == '"') return position;
                }
                position++;
                continue;
            }
            if (character == '}' && depth == 0)
            {
                var run = 0;
                while (position + run < Text.Length && run < closers && Text[position + run] == '}') run++;
                if (run >= closers) return position + run;
                position += run;
                continue;
            }
            if (character == ':' && depth == 0)
            {
                if (position + 1 < Text.Length && Text[position + 1] == ':')
                {
                    position += 2;
                    continue;
                }
                format = true;
                position++;
                continue;
            }
            if (character is '{' or '(' or '[') depth++;
            else if (character is '}' or ')' or ']' && depth > 0) depth--;
            if (character is '"' or '\'' or '$' or '@' || (character == '/' && position + 1 < Text.Length && Text[position + 1] is '/' or '*'))
            {
                position = Next(position, null);
                continue;
            }
            position++;
        }
        return position;
    }
}

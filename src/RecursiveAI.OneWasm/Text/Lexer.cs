using System.Buffers;
using System.Text;

namespace RecursiveAI.OneWasm.Text;

internal enum TokenKind : byte
{
    End,
    Open,
    Close,

    /// <summary>A keyword, number or identifier written without quotes.</summary>
    Word,

    /// <summary>A string literal, quotes included.</summary>
    String,

    /// <summary>A quoted identifier, <c>$"..."</c>.</summary>
    QuotedId,
}

/// <summary>A token; for an opening parenthesis <paramref name="Match"/> is the index of the closing one.</summary>
internal record struct Token(TokenKind Kind, int Start, int Length, int Match);

/// <summary>
/// Splits text into tokens (specification section "Lexical Format"). White space, comments and annotations
/// are dropped, parentheses are matched, and nothing recurses, whatever the nesting.
/// </summary>
internal sealed class Lexer
{
    private static readonly SearchValues<char> IdChars = SearchValues.Create(
        "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz!#$%&'*+-./:<=>?@\\^_`|~");

    private readonly string _text;

    private Lexer(string text) => _text = text;

    /// <summary>The tokens of <paramref name="text"/>, ending with one of kind <see cref="TokenKind.End"/>.</summary>
    public static Token[] Lex(string text) => new Lexer(text).Run();

    /// <summary>An error at a character offset, with its line and column (both from 1) in the message.</summary>
    public static WasmCompileException Error(string text, int offset, string message)
    {
        offset = Math.Min(offset, text.Length);
        int line = 1;
        int lineStart = 0;
        for (int i = 0; i < offset; i++)
        {
            // "\r\n" is one line break, as are "\n" and "\r" alone.
            if (text[i] == '\n' || (text[i] == '\r' && (i + 1 >= text.Length || text[i + 1] != '\n')))
            {
                line++;
                lineStart = i + 1;
            }
        }

        return new WasmCompileException($"line {line}, column {offset - lineStart + 1}: {message}", offset);
    }

    /// <summary>The bytes a string literal stands for; <paramref name="start"/> is at its opening quote.</summary>
    public static void DecodeString(string text, int start, int length, ByteWriter into)
    {
        int end = start + length - 1;
        Span<byte> utf8 = stackalloc byte[4];
        for (int i = start + 1; i < end;)
        {
            char c = text[i];
            if (c != '\\')
            {
                if (Rune.DecodeFromUtf16(text.AsSpan(i, end - i), out Rune rune, out int used) != OperationStatus.Done)
                {
                    throw Error(text, i, "malformed UTF-8 encoding");
                }

                into.Bytes(utf8[..rune.EncodeToUtf8(utf8)]);
                i += used;
                continue;
            }

            char next = text[i + 1];
            i += 2;
            switch (next)
            {
                case 't': into.Byte('\t'); break;
                case 'n': into.Byte('\n'); break;
                case 'r': into.Byte('\r'); break;
                case '"': into.Byte('"'); break;
                case '\'': into.Byte('\''); break;
                case '\\': into.Byte('\\'); break;
                case 'u':
                    int scalar = 0;
                    int digits = 0;
                    if (i < end && text[i] == '{')
                    {
                        for (i++; i < end && text[i] != '}'; i++)
                        {
                            if (text[i] == '_' && digits > 0 && char.IsAsciiHexDigit(text[i + 1]))
                            {
                                continue;
                            }

                            if (!char.IsAsciiHexDigit(text[i]) || scalar > 0x10FFFF)
                            {
                                throw Error(text, i, "malformed escape");
                            }

                            scalar = (scalar * 16) + Hex(text[i]);
                            digits++;
                        }
                    }

                    if (digits == 0 || i >= end || !Rune.IsValid(scalar))
                    {
                        throw Error(text, i, "malformed escape");
                    }

                    into.Bytes(utf8[..new Rune(scalar).EncodeToUtf8(utf8)]);
                    i++;
                    break;
                default:
                    if (!char.IsAsciiHexDigit(next) || i >= end || !char.IsAsciiHexDigit(text[i]))
                    {
                        throw Error(text, i - 2, "malformed escape");
                    }

                    into.Byte((byte)((Hex(next) * 16) + Hex(text[i])));
                    i++;
                    break;
            }
        }
    }

    public static int Hex(char c) => c <= '9' ? c - '0' : (c | 0x20) - 'a' + 10;

    private Token[] Run()
    {
        var tokens = new List<Token>(Math.Min(_text.Length / 4, 1 << 16) + 1);
        var open = new Stack<int>();
        int i = 0;
        while ((i = SkipSpace(i)) < _text.Length)
        {
            char c = _text[i];
            if (c == '(')
            {
                if (i + 1 < _text.Length && _text[i + 1] == '@')
                {
                    i = SkipAnnotation(i);
                    continue;
                }

                open.Push(tokens.Count);
                tokens.Add(new Token(TokenKind.Open, i++, 1, 0));
            }
            else if (c == ')')
            {
                if (!open.TryPop(out int match))
                {
                    throw Error(_text, i, "unexpected ')'");
                }

                tokens[match] = tokens[match] with { Match = tokens.Count };
                tokens.Add(new Token(TokenKind.Close, i++, 1, 0));
            }
            else
            {
                int end = Atom(i, out TokenKind kind);
                if (kind == TokenKind.End)
                {
                    throw Error(_text, i, "unknown operator");
                }

                tokens.Add(new Token(kind, i, end - i, 0));
                i = end;
            }
        }

        if (open.Count > 0)
        {
            throw Error(_text, tokens[open.Peek()].Start, "unclosed '('");
        }

        tokens.Add(new Token(TokenKind.End, _text.Length, 0, 0));
        return [.. tokens];
    }

    // Reads the longest run of characters that are not white space, parentheses or comments. Such a run is one
    // word or one string; anything else is a reserved token, reported as kind End.
    private int Atom(int i, out TokenKind kind)
    {
        int start = i;
        int strings = 0;
        bool other = false;
        bool words = false;
        while (i < _text.Length)
        {
            char c = _text[i];
            if (c == '"')
            {
                i = SkipString(i);
                strings++;
            }
            else if (IdChars.Contains(c))
            {
                words = true;
                i++;
            }
            else if (c is ',' or '[' or ']' or '{' or '}' || (c == ';' && !(i + 1 < _text.Length && _text[i + 1] == ';')))
            {
                other = true;
                i++;
            }
            else
            {
                break;
            }
        }

        if (i == start)
        {
            throw Error(_text, i, "illegal character");
        }

        kind = other || strings > 1 ? TokenKind.End
            : strings == 0 ? TokenKind.Word
            : !words ? TokenKind.String
            : i - start > 3 && _text[start] == '$' && _text[start + 1] == '"' && _text[i - 1] == '"' ? TokenKind.QuotedId
            : TokenKind.End;
        return i;
    }

    private int SkipString(int start)
    {
        for (int i = start + 1; i < _text.Length; i++)
        {
            char c = _text[i];
            if (c == '"')
            {
                return i + 1;
            }

            if (c < 0x20 || c == 0x7F)
            {
                throw Error(_text, i, "illegal character in string");
            }

            if (c == '\\')
            {
                i++;
            }
        }

        throw Error(_text, start, "unclosed string");
    }

    private int SkipSpace(int i)
    {
        while (i < _text.Length)
        {
            char c = _text[i];
            char next = i + 1 < _text.Length ? _text[i + 1] : '\0';
            if (c is ' ' or '\t' or '\n' or '\r')
            {
                i++;
            }
            else if (c == ';' && next == ';')
            {
                int end = _text.AsSpan(i).IndexOfAny('\n', '\r');
                i = end < 0 ? _text.Length : i + end;
            }
            else if (c == '(' && next == ';')
            {
                int start = i;
                int depth = 0;
                do
                {
                    if (i + 1 >= _text.Length)
                    {
                        throw Error(_text, start, "unclosed comment");
                    }

                    if (_text[i] == '(' && _text[i + 1] == ';')
                    {
                        depth++;
                        i += 2;
                    }
                    else if (_text[i] == ';' && _text[i + 1] == ')')
                    {
                        depth--;
                        i += 2;
                    }
                    else
                    {
                        i++;
                    }
                }
                while (depth > 0);
            }
            else
            {
                break;
            }
        }

        return i;
    }

    // "(@id ...)" counts as white space; its content only has to be made of tokens with balanced parentheses.
    private int SkipAnnotation(int start)
    {
        int i = start + 2;
        if (i < _text.Length && _text[i] == '"')
        {
            int end = SkipString(i);
            var name = new ByteWriter();
            DecodeString(_text, i, end - i, name);
            if (name.Length == 0 || !System.Text.Unicode.Utf8.IsValid(name.Span))
            {
                throw Error(_text, i, "malformed annotation id");
            }

            i = end;
        }
        else if (i >= _text.Length || !IdChars.Contains(_text[i]))
        {
            throw Error(_text, start, "empty annotation id");
        }

        int depth = 1;
        while (depth > 0)
        {
            i = SkipSpace(i);
            if (i >= _text.Length)
            {
                throw Error(_text, start, "unclosed annotation");
            }

            if (_text[i] is '(' or ')')
            {
                depth += _text[i++] == '(' ? 1 : -1;
            }
            else
            {
                i = Atom(i, out _);
            }
        }

        return i;
    }
}

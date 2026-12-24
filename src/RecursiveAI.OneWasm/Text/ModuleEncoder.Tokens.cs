using System.Text;
using System.Text.Unicode;

namespace RecursiveAI.OneWasm.Text;

// Reading tokens, names, numbers and types.
internal sealed partial class ModuleEncoder
{
    private Token Current => _tokens[_at];

    private ReadOnlySpan<char> Text(Token token) => _text.AsSpan(token.Start, token.Length);

    private WasmCompileException Error(string message) => Lexer.Error(_text, Current.Start, message);

    private WasmCompileException Unexpected() =>
        Error(Current.Kind == TokenKind.End ? "unexpected end" : "unexpected token");

    private bool IsWord(string word) => Current.Kind == TokenKind.Word && Text(Current).SequenceEqual(word);

    // Whether the cursor is at "(keyword".
    private bool At(string keyword) =>
        Current.Kind == TokenKind.Open && _tokens[_at + 1] is { Kind: TokenKind.Word } next && Text(next).SequenceEqual(keyword);

    private bool TryOpen(string keyword)
    {
        if (!At(keyword))
        {
            return false;
        }

        _at += 2;
        return true;
    }

    private void Open()
    {
        if (Current.Kind != TokenKind.Open)
        {
            throw Unexpected();
        }

        _at++;
    }

    private void Close()
    {
        if (Current.Kind != TokenKind.Close)
        {
            throw Unexpected();
        }

        _at++;
    }

    private string Keyword()
    {
        if (Current.Kind != TokenKind.Word)
        {
            throw Unexpected();
        }

        return Text(_tokens[_at++]).ToString();
    }

    private void Expect(string keyword)
    {
        if (!IsWord(keyword))
        {
            throw Unexpected();
        }

        _at++;
    }

    private bool IsIndex(Token token) => token.Kind == TokenKind.QuotedId
        || (token.Kind == TokenKind.Word && (_text[token.Start] == '$' || char.IsAsciiDigit(_text[token.Start])));

    private bool AtIndex() => IsIndex(Current);

    private bool AtNumber() => Current.Kind == TokenKind.Word && char.IsAsciiDigit(_text[Current.Start]);

    // An identifier as "$name", in either way of writing it, or null.
    private string? TryId()
    {
        Token token = Current;
        if (token.Kind == TokenKind.Word && _text[token.Start] == '$')
        {
            if (token.Length == 1)
            {
                throw Error("empty identifier");
            }

            _at++;
            return Text(token).ToString();
        }

        if (token.Kind != TokenKind.QuotedId)
        {
            return null;
        }

        var bytes = new ByteWriter();
        Lexer.DecodeString(_text, token.Start + 1, token.Length - 1, bytes);
        if (bytes.Length == 0 || !Utf8.IsValid(bytes.Span))
        {
            throw Error("malformed identifier");
        }

        _at++;
        return "$" + Encoding.UTF8.GetString(bytes.Span);
    }

    private uint Index(Space space)
    {
        if (AtNumber())
        {
            return (uint)Unsigned(uint.MaxValue);
        }

        int start = _at;
        string name = TryId() ?? throw Unexpected();
        int end = _at;
        _at = start;
        uint index = space.Find(this, name);
        _at = end;
        return index;
    }

    private ulong Unsigned(ulong max)
    {
        if (Current.Kind != TokenKind.Word)
        {
            throw Unexpected();
        }

        if (!Numbers.TryUnsigned(Text(Current), max, out ulong value))
        {
            throw Error("malformed or out of range number");
        }

        _at++;
        return value;
    }

    // The bit pattern of an integer literal.
    private ulong Integer(int bits)
    {
        if (Current.Kind != TokenKind.Word)
        {
            throw Unexpected();
        }

        if (!Numbers.TryInteger(Text(Current), bits, out ulong value))
        {
            throw Error("malformed or out of range integer");
        }

        _at++;
        return value;
    }

    private ulong Float(int bits)
    {
        if (Current.Kind != TokenKind.Word)
        {
            throw Unexpected();
        }

        if (!Numbers.TryFloat(Text(Current), bits, out ulong value))
        {
            throw Error("malformed or out of range float");
        }

        _at++;
        return value;
    }

    // The UTF-8 bytes of a name (specification section "Names").
    private byte[] Name()
    {
        if (Current.Kind != TokenKind.String)
        {
            throw Unexpected();
        }

        var bytes = new ByteWriter();
        Lexer.DecodeString(_text, Current.Start, Current.Length, bytes);
        if (!Utf8.IsValid(bytes.Span))
        {
            throw Error("malformed UTF-8 encoding");
        }

        _at++;
        return bytes.Span.ToArray();
    }

    // A value type as the binary format writes it. Code is its first byte; after 0x63 (nullable reference)
    // and 0x64 comes Heap, a type index or a negative number for an abstract heap type.
    private readonly record struct ValType(int Code, long Heap = 0)
    {
        public bool Nullable => Code != 0x64;

        public long HeapType => Code is 0x63 or 0x64 ? Heap : Code - 0x80;
    }

    private static void WriteType(ByteWriter into, ValType type)
    {
        into.Byte(type.Code);
        if (type.Code is 0x63 or 0x64)
        {
            into.Signed(type.Heap);
        }
    }

    private static bool TryShorthand(ReadOnlySpan<char> name, out int code)
    {
        code = name switch
        {
            "funcref" => 0x70,
            "externref" => 0x6F,
            "anyref" => 0x6E,
            "eqref" => 0x6D,
            "i31ref" => 0x6C,
            "structref" => 0x6B,
            "arrayref" => 0x6A,
            "exnref" => 0x69,
            "nullref" => 0x71,
            "nullexternref" => 0x72,
            "nullfuncref" => 0x73,
            "nullexnref" => 0x74,
            _ => 0,
        };
        return code != 0;
    }

    private long HeapType()
    {
        if (AtIndex())
        {
            return Index(_types);
        }

        int code = Keyword() switch
        {
            "func" => 0x70,
            "extern" => 0x6F,
            "any" => 0x6E,
            "eq" => 0x6D,
            "i31" => 0x6C,
            "struct" => 0x6B,
            "array" => 0x6A,
            "exn" => 0x69,
            "none" => 0x71,
            "noextern" => 0x72,
            "nofunc" => 0x73,
            "noexn" => 0x74,
            _ => throw Error("unknown heap type"),
        };
        return code - 0x80;
    }

    private ValType ReferenceType()
    {
        if (Current.Kind == TokenKind.Word && TryShorthand(Text(Current), out int shorthand))
        {
            _at++;
            return new ValType(shorthand);
        }

        if (!TryOpen("ref"))
        {
            throw Unexpected();
        }

        bool nullable = IsWord("null");
        if (nullable)
        {
            _at++;
        }

        long heap = HeapType();
        Close();

        // "(ref null func)" is the same type as "funcref" and is written the same way.
        return nullable && heap < 0 ? new ValType((int)heap + 0x80) : new ValType(nullable ? 0x63 : 0x64, heap);
    }

    private ValType ValueType()
    {
        int code = Current.Kind != TokenKind.Word ? 0 : Text(Current) switch
        {
            "i32" => 0x7F,
            "i64" => 0x7E,
            "f32" => 0x7D,
            "f64" => 0x7C,
            "v128" => 0x7B,
            _ => 0,
        };
        if (code == 0)
        {
            return ReferenceType();
        }

        _at++;
        return new ValType(code);
    }

    // "(param ...)* (result ...)*". Parameters are refused when the list for them is null. With names null,
    // none may be named.
    private void ParametersAndResults(List<ValType>? parameters, List<string?>? names, List<ValType> results)
    {
        while (parameters is not null && TryOpen("param"))
        {
            int start = _at;
            if (TryId() is { } id)
            {
                if (names is null)
                {
                    _at = start;
                    throw Unexpected();
                }

                names.Add(id);
                parameters.Add(ValueType());
            }
            else
            {
                while (Current.Kind != TokenKind.Close)
                {
                    names?.Add(null);
                    parameters.Add(ValueType());
                }
            }

            Close();
        }

        while (TryOpen("result"))
        {
            while (Current.Kind != TokenKind.Close)
            {
                results.Add(ValueType());
            }

            Close();
        }
    }

    // "(type x)? (param ...)* (result ...)*": the index of the function type it names, and how many
    // parameters that has (specification section "Type Uses").
    private uint TypeUse(List<string?>? names, out uint parameterCount, bool namesAllowed = true)
    {
        uint? given = null;
        if (TryOpen("type"))
        {
            given = Index(_types);
            Close();
        }

        var parameters = new List<ValType>();
        var results = new List<ValType>();
        bool inline = At("param") || At("result");
        ParametersAndResults(parameters, namesAllowed ? names ?? [] : null, results);
        if (given is not { } index)
        {
            parameterCount = (uint)parameters.Count;
            return FunctionTypeIndex([.. parameters], [.. results]);
        }

        TypeInfo? info = index < _typeInfos.Count ? _typeInfos[(int)index] : null;
        if (inline && !(info?.Parameters is { } expected
            && expected.AsSpan().SequenceEqual(parameters.ToArray()) && info.Results.AsSpan().SequenceEqual(results.ToArray())))
        {
            throw Error("inline function type does not match its type");
        }

        // A missing or non-function type is for validation to report.
        parameterCount = (uint)(info?.Parameters?.Length ?? 0);
        return index;
    }

    // The first type that is this function type alone; a new one at the end of the types if there is none.
    private uint FunctionTypeIndex(ValType[] parameters, ValType[] results)
    {
        string signature = Signature(parameters, results);
        if (!_functionTypes.TryGetValue(signature, out uint index))
        {
            index = (uint)_typeInfos.Count;
            _functionTypes.Add(signature, index);
            _typeInfos.Add(new TypeInfo { Parameters = parameters, Results = results });
            WriteFunctionType(_typeSection.Bytes, parameters, results);
            _typeSection.Count++;
        }

        return index;
    }

    private static void WriteFunctionType(ByteWriter into, ValType[] parameters, ValType[] results)
    {
        into.Byte(0x60);
        into.Unsigned((uint)parameters.Length);
        foreach (ValType type in parameters)
        {
            WriteType(into, type);
        }

        into.Unsigned((uint)results.Length);
        foreach (ValType type in results)
        {
            WriteType(into, type);
        }
    }

    private static string Signature(ValType[] parameters, ValType[] results)
    {
        var bytes = new ByteWriter();
        WriteFunctionType(bytes, parameters, results);
        return Encoding.Latin1.GetString(bytes.Span);
    }
}

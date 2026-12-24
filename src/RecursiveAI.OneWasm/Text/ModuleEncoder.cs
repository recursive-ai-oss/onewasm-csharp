using System.Text;

namespace RecursiveAI.OneWasm.Text;

/// <summary>
/// Turns the fields of one module into the binary format (specification section "Modules" of the text format).
/// A first pass names everything, so that uses may come before definitions; the type definitions are read
/// next; then every other field is encoded in order.
/// </summary>
internal sealed partial class ModuleEncoder
{
    private readonly string _text;
    private readonly WasmLimits _limits;
    private readonly bool _legacySegments;
    private readonly Token[] _tokens;
    private int _at;

    private readonly Space _types = new("type");
    private readonly Space _functions = new("function");
    private readonly Space _tables = new("table");
    private readonly Space _memories = new("memory");
    private readonly Space _globals = new("global");
    private readonly Space _tags = new("tag");
    private readonly Space _elements = new("elem segment");
    private readonly Space _datas = new("data segment");

    // By type index. Explicit definitions first, then those that type uses add.
    private readonly List<TypeInfo> _typeInfos = [];
    private readonly Dictionary<string, uint> _functionTypes = new(StringComparer.Ordinal);

    private readonly Section _typeSection = new();
    private readonly Section _importSection = new();
    private readonly Section _functionSection = new();
    private readonly Section _tableSection = new();
    private readonly Section _memorySection = new();
    private readonly Section _tagSection = new();
    private readonly Section _globalSection = new();
    private readonly Section _exportSection = new();
    private readonly Section _elementSection = new();
    private readonly Section _codeSection = new();
    private readonly Section _dataSection = new();
    private uint? _start;
    private bool _needsDataCount;
    private bool _defined;

    // How many functions, tables, memories, globals and tags have been encoded, by external kind.
    private readonly uint[] _next = new uint[5];

    public ModuleEncoder(string text, WasmLimits limits, bool legacySegments)
    {
        _text = text;
        _limits = limits;
        _legacySegments = legacySegments;
        _tokens = Lexer.Lex(text);
    }

    public byte[] Encode()
    {
        bool wrapped = TryOpen("module");
        if (wrapped)
        {
            TryId();
        }

        var fields = new List<int>();
        while (Current.Kind == TokenKind.Open)
        {
            fields.Add(_at);
            _at = Current.Match + 1;
        }

        if (wrapped)
        {
            Close();
        }

        if (Current.Kind != TokenKind.End)
        {
            throw Unexpected();
        }

        foreach (int field in fields)
        {
            Declare(field);
        }

        foreach (int field in fields)
        {
            _at = field + 1;
            if (IsWord("type"))
            {
                TypeDefinitions(1);
            }
            else if (IsWord("rec"))
            {
                _at++;
                TypeDefinitions(null);
            }
        }

        foreach (int field in fields)
        {
            _at = field + 1;
            Field();
        }

        return Assemble();
    }

    // First pass: give every definition its index and name.
    private void Declare(int field)
    {
        _at = field + 1;
        string keyword = Keyword();
        switch (keyword)
        {
            case "type":
                _types.Add(this, TryId());
                break;
            case "rec":
                while (At("type"))
                {
                    int close = Current.Match;
                    _at += 2;
                    _types.Add(this, TryId());
                    _at = close + 1;
                }

                break;
            case "import":
                for (int i = 0; i < 2 && Current.Kind == TokenKind.String; i++)
                {
                    _at++;
                }

                if (Current.Kind == TokenKind.Open)
                {
                    _at++;
                    SpaceOf(Keyword()).Add(this, TryId());
                }

                break;
            case "func":
            case "global":
            case "tag":
                SpaceOf(keyword).Add(this, TryId());
                break;
            case "table":
            case "memory":
                SpaceOf(keyword).Add(this, TryId());
                string segment = keyword == "table" ? "elem" : "data";
                for (; Current.Kind is not (TokenKind.Close or TokenKind.End); _at++)
                {
                    if (Current.Kind == TokenKind.Open)
                    {
                        if (At(segment))
                        {
                            (keyword == "table" ? _elements : _datas).Add(this, null);
                        }

                        _at = Current.Match;
                    }
                }

                break;
            case "elem":
                DeclareSegment(_elements, _tables);
                break;
            case "data":
                DeclareSegment(_datas, _memories);
                break;
            case "export":
            case "start":
                break;
            default:
                _at--;
                throw Error("unknown module field");
        }
    }

    private void DeclareSegment(Space space, Space target)
    {
        string? id = TryId();
        if (_legacySegments && id is not null && space.Contains(id) && target.Contains(id))
        {
            id = null;
        }

        space.Add(this, id);
    }

    private Space SpaceOf(string keyword) => keyword switch
    {
        "func" => _functions,
        "table" => _tables,
        "memory" => _memories,
        "global" => _globals,
        "tag" => _tags,
        _ => throw Error("unknown import kind"),
    };

    // A "(type ...)" field (count 1, cursor at the keyword) or a whole recursion group (count null).
    private void TypeDefinitions(uint? count)
    {
        ByteWriter into = _typeSection.Bytes;
        _typeSection.Count++;
        if (count is not null)
        {
            _at++;
            SubType(into, alone: true);
            return;
        }

        var members = new List<int>();
        while (At("type"))
        {
            members.Add(_at);
            _at = Current.Match + 1;
        }

        Close();
        into.Byte(0x4E);
        into.Unsigned((uint)members.Count);
        foreach (int member in members)
        {
            _at = member + 2;
            SubType(into, members.Count == 1);
        }
    }

    // The rest of "(type id? subtype)".
    private void SubType(ByteWriter into, bool alone)
    {
        TryId();
        bool final = true;
        var supers = new List<uint>();
        bool sub = TryOpen("sub");
        if (sub)
        {
            final = IsWord("final");
            if (final)
            {
                _at++;
            }

            while (AtIndex())
            {
                supers.Add(Index(_types));
            }
        }

        if (!final || supers.Count > 0)
        {
            into.Byte(final ? 0x4F : 0x50);
            into.Unsigned((uint)supers.Count);
            foreach (uint super in supers)
            {
                into.Unsigned(super);
            }
        }

        var info = new TypeInfo();
        if (TryOpen("func"))
        {
            var parameters = new List<ValType>();
            var results = new List<ValType>();
            ParametersAndResults(parameters, [], results);
            info.Parameters = [.. parameters];
            info.Results = [.. results];
            WriteFunctionType(into, info.Parameters, info.Results);
            if (alone && final && supers.Count == 0)
            {
                _functionTypes.TryAdd(Signature(info.Parameters, info.Results), (uint)_typeInfos.Count);
            }
        }
        else if (TryOpen("struct"))
        {
            var fields = new ByteWriter();
            uint count = 0;
            info.Fields = new Space("field");
            while (TryOpen("field"))
            {
                if (TryId() is { } id)
                {
                    info.Fields.Add(this, id);
                    FieldType(fields);
                    count++;
                }
                else
                {
                    while (Current.Kind != TokenKind.Close)
                    {
                        info.Fields.Add(this, null);
                        FieldType(fields);
                        count++;
                    }
                }

                Close();
            }

            into.Byte(0x5F);
            into.Unsigned(count);
            into.Bytes(fields.Span);
        }
        else if (TryOpen("array"))
        {
            into.Byte(0x5E);
            FieldType(into);
        }
        else
        {
            throw Unexpected();
        }

        Close();
        if (sub)
        {
            Close();
        }

        Close();
        _typeInfos.Add(info);
    }

    private void FieldType(ByteWriter into)
    {
        bool mutable = TryOpen("mut");
        if (IsWord("i8") || IsWord("i16"))
        {
            into.Byte(IsWord("i8") ? 0x78 : 0x77);
            _at++;
        }
        else
        {
            WriteType(into, ValueType());
        }

        into.Byte(mutable ? 1 : 0);
        if (mutable)
        {
            Close();
        }
    }

    private void Field()
    {
        string keyword = Keyword();
        switch (keyword)
        {
            case "import":
                {
                    byte[] module = Name();
                    byte[] name = Name();
                    Open();
                    string kind = Keyword();
                    SpaceOf(kind);
                    TryId();
                    Import(module, name, kind);
                    Close();
                    break;
                }

            case "func" or "table" or "memory" or "global" or "tag":
                Definition(keyword);
                break;
            case "export":
                {
                    byte[] name = Name();
                    Open();
                    string kind = Keyword();
                    Export(name, KindCode(kind), Index(SpaceOf(kind)));
                    Close();
                    break;
                }

            case "start":
                if (_start is not null)
                {
                    throw Error("multiple start sections");
                }

                _start = Index(_functions);
                break;
            case "elem":
                ElementField();
                break;
            case "data":
                DataField();
                break;
            default:
                // Types are done already.
                return;
        }

        Close();
    }

    private static byte KindCode(string keyword) => keyword switch
    {
        "func" => 0,
        "table" => 1,
        "memory" => 2,
        "global" => 3,
        _ => 4,
    };

    private void Export(ReadOnlySpan<byte> name, byte kind, uint index)
    {
        _exportSection.Count++;
        _exportSection.Bytes.Prefixed(name);
        _exportSection.Bytes.Byte(kind);
        _exportSection.Bytes.Unsigned(index);
    }

    // The cursor is after the kind and name of an import description.
    private void Import(ReadOnlySpan<byte> module, ReadOnlySpan<byte> name, string kind)
    {
        if (_defined)
        {
            throw Error("import after a definition");
        }

        ByteWriter into = _importSection.Bytes;
        _importSection.Count++;
        into.Prefixed(module);
        into.Prefixed(name);
        byte code = KindCode(kind);
        into.Byte(code);
        _next[code]++;
        switch (kind)
        {
            case "func":
                into.Unsigned(TypeUse(null, out _));
                break;
            case "table":
                {
                    bool wide = AddressType();
                    var limits = new ByteWriter();
                    Limits(limits, wide);
                    WriteType(into, ReferenceType());
                    into.Bytes(limits.Span);
                    break;
                }

            case "memory":
                MemoryLimits(into, AddressType());
                break;
            case "global":
                GlobalType(into);
                break;
            default:
                into.Byte(0);
                into.Unsigned(TypeUse(null, out _));
                break;
        }
    }

    // "(func ...)" and the like, with inline exports and imports. The cursor is after the keyword.
    private void Definition(string keyword)
    {
        TryId();
        byte kind = KindCode(keyword);
        uint index = _next[kind];
        while (TryOpen("export"))
        {
            Export(Name(), kind, index);
            Close();
        }

        if (TryOpen("import"))
        {
            byte[] module = Name();
            byte[] name = Name();
            Close();
            Import(module, name, keyword);
            return;
        }

        _defined = true;
        _next[kind]++;
        switch (keyword)
        {
            case "func":
                Function();
                break;
            case "table":
                TableDefinition(index);
                break;
            case "memory":
                MemoryDefinition(index);
                break;
            case "global":
                _globalSection.Count++;
                GlobalType(_globalSection.Bytes);
                ConstantExpression(_globalSection.Bytes);
                break;
            default:
                _tagSection.Count++;
                _tagSection.Bytes.Byte(0);
                _tagSection.Bytes.Unsigned(TypeUse(null, out _));
                break;
        }
    }

    private void GlobalType(ByteWriter into)
    {
        bool mutable = TryOpen("mut");
        WriteType(into, ValueType());
        into.Byte(mutable ? 1 : 0);
        if (mutable)
        {
            Close();
        }
    }

    // "i32" or "i64" before limits; returns whether addresses are 64 bits.
    private bool AddressType()
    {
        bool wide = IsWord("i64");
        if (wide || IsWord("i32"))
        {
            _at++;
        }

        return wide;
    }

    private void Limits(ByteWriter into, bool wide)
    {
        ulong minimum = Unsigned(ulong.MaxValue);
        ulong? maximum = AtNumber() ? Unsigned(ulong.MaxValue) : null;
        WriteLimits(into, wide, minimum, maximum);
    }

    // A memory's limits may end in "shared" (threads proposal, "Text Format").
    private void MemoryLimits(ByteWriter into, bool wide)
    {
        ulong minimum = Unsigned(ulong.MaxValue);
        ulong? maximum = AtNumber() ? Unsigned(ulong.MaxValue) : null;
        bool shared = IsWord("shared");
        _at += shared ? 1 : 0;
        WriteLimits(into, wide, minimum, maximum, shared);
    }

    private static void WriteLimits(ByteWriter into, bool wide, ulong minimum, ulong? maximum, bool shared = false)
    {
        into.Byte((wide ? 4 : 0) | (shared ? 2 : 0) | (maximum is null ? 0 : 1));
        into.Unsigned(minimum);
        if (maximum is { } max)
        {
            into.Unsigned(max);
        }
    }

    private void TableDefinition(uint index)
    {
        ByteWriter into = _tableSection.Bytes;
        _tableSection.Count++;
        bool wide = AddressType();
        if (AtNumber())
        {
            var limits = new ByteWriter();
            Limits(limits, wide);
            ValType type = ReferenceType();
            bool initialized = Current.Kind != TokenKind.Close;
            if (initialized)
            {
                into.Byte(0x40);
                into.Byte(0);
            }

            WriteType(into, type);
            into.Bytes(limits.Span);
            if (initialized)
            {
                ConstantExpression(into);
            }

            return;
        }

        // "reftype (elem ...)": a table exactly as large as the segment that fills it.
        ValType elementType = ReferenceType();
        Open();
        Expect("elem");
        var items = new ByteWriter();
        bool expressions = Current.Kind == TokenKind.Open;
        uint count = expressions ? ElementExpressions(items) : FunctionIndices(items);
        Close();
        WriteType(into, elementType);
        WriteLimits(into, wide, count, count);

        var offset = new ByteWriter();
        offset.Byte(wide ? 0x42 : 0x41);
        offset.Byte(0);
        offset.Byte(0x0B);
        if (!expressions && elementType != new ValType(0x70))
        {
            // Function indices have the type funcref; for another type write them as expressions of it.
            expressions = true;
            items = AsExpressions(items.Span, count);
        }

        ActiveElement(index, offset.Span, expressions, elementType, count, items.Span);
    }

    private static ByteWriter AsExpressions(ReadOnlySpan<byte> indices, uint count)
    {
        var result = new ByteWriter();
        int at = 0;
        for (uint i = 0; i < count; i++)
        {
            result.Byte(0xD2);
            byte next;
            do
            {
                next = indices[at++];
                result.Byte(next);
            }
            while (next >= 0x80);

            result.Byte(0x0B);
        }

        return result;
    }

    private void MemoryDefinition(uint index)
    {
        _memorySection.Count++;
        bool wide = AddressType();
        if (!TryOpen("data"))
        {
            MemoryLimits(_memorySection.Bytes, wide);
            return;
        }

        // "(data ...)": a memory just large enough for the segment that fills it.
        ByteWriter bytes = Strings();
        Close();
        ulong pages = ((ulong)bytes.Length + WasmMemory.PageSize - 1) / WasmMemory.PageSize;
        WriteLimits(_memorySection.Bytes, wide, pages, pages);
        var offset = new ByteWriter();
        offset.Byte(wide ? 0x42 : 0x41);
        offset.Byte(0);
        offset.Byte(0x0B);
        ActiveData(index, offset.Span, bytes.Span);
    }

    private ByteWriter Strings()
    {
        var bytes = new ByteWriter();
        while (Current.Kind == TokenKind.String)
        {
            Lexer.DecodeString(_text, Current.Start, Current.Length, bytes);
            _at++;
        }

        return bytes;
    }

    private void DataField()
    {
        TryId();
        uint memory = 0;
        bool active = false;
        if (TryOpen("memory"))
        {
            memory = Index(_memories);
            Close();
            active = true;
        }
        else if (_legacySegments && AtIndex())
        {
            memory = Index(_memories);
            active = true;
        }

        var offset = new ByteWriter();
        if (active || Current.Kind == TokenKind.Open)
        {
            Offset(offset);
            ActiveData(memory, offset.Span, Strings().Span);
        }
        else
        {
            _dataSection.Count++;
            _dataSection.Bytes.Byte(1);
            _dataSection.Bytes.Prefixed(Strings().Span);
        }
    }

    private void ActiveData(uint memory, ReadOnlySpan<byte> offset, ReadOnlySpan<byte> bytes)
    {
        ByteWriter into = _dataSection.Bytes;
        _dataSection.Count++;
        into.Byte(memory == 0 ? 0 : 2);
        if (memory != 0)
        {
            into.Unsigned(memory);
        }

        into.Bytes(offset);
        into.Prefixed(bytes);
    }

    // "(offset instr*)" or one folded instruction.
    private void Offset(ByteWriter into)
    {
        if (TryOpen("offset"))
        {
            ConstantExpression(into);
            Close();
        }
        else if (Current.Kind == TokenKind.Open)
        {
            ConstantExpression(into, single: true);
        }
        else
        {
            throw Unexpected();
        }
    }

    private bool AtReferenceType() =>
        At("ref") || (Current.Kind == TokenKind.Word && TryShorthand(Text(Current), out _));

    private void ElementField()
    {
        TryId();
        bool declarative = IsWord("declare");
        uint table = 0;
        bool explicitTable = false;
        if (declarative)
        {
            _at++;
        }
        else if (TryOpen("table"))
        {
            table = Index(_tables);
            Close();
            explicitTable = true;
        }
        else if (_legacySegments && AtIndex())
        {
            table = Index(_tables);
            explicitTable = true;
        }

        var offset = new ByteWriter();
        bool active = explicitTable || (!declarative && Current.Kind == TokenKind.Open && !At("ref"));
        if (active)
        {
            Offset(offset);
        }

        var items = new ByteWriter();
        uint count;
        bool expressions = false;
        var type = new ValType(0x70);
        if (IsWord("func"))
        {
            _at++;
            count = FunctionIndices(items);
        }
        else if (AtReferenceType())
        {
            expressions = true;
            type = ReferenceType();
            count = ElementExpressions(items);
        }
        else if (active && (!explicitTable || _legacySegments))
        {
            // "func" may be left out where the table is.
            count = FunctionIndices(items);
        }
        else
        {
            throw Unexpected();
        }

        if (active)
        {
            ActiveElement(table, offset.Span, expressions, type, count, items.Span);
            return;
        }

        ByteWriter into = _elementSection.Bytes;
        _elementSection.Count++;
        into.Byte((declarative ? 3 : 1) | (expressions ? 4 : 0));
        if (expressions)
        {
            WriteType(into, type);
        }
        else
        {
            into.Byte(0);
        }

        into.Unsigned(count);
        into.Bytes(items.Span);
    }

    private void ActiveElement(
        uint table, ReadOnlySpan<byte> offset, bool expressions, ValType type, uint count, ReadOnlySpan<byte> items)
    {
        ByteWriter into = _elementSection.Bytes;
        _elementSection.Count++;

        // The short forms leave out table 0 and the type funcref.
        bool brief = table == 0 && (!expressions || type == new ValType(0x70));
        into.Byte((brief ? 0 : 2) | (expressions ? 4 : 0));
        if (!brief)
        {
            into.Unsigned(table);
        }

        into.Bytes(offset);
        if (!brief)
        {
            if (expressions)
            {
                WriteType(into, type);
            }
            else
            {
                into.Byte(0);
            }
        }

        into.Unsigned(count);
        into.Bytes(items);
    }

    private uint FunctionIndices(ByteWriter into)
    {
        uint count = 0;
        for (; AtIndex(); count++)
        {
            into.Unsigned(Index(_functions));
        }

        return count;
    }

    private uint ElementExpressions(ByteWriter into)
    {
        uint count = 0;
        for (; Current.Kind == TokenKind.Open; count++)
        {
            if (TryOpen("item"))
            {
                ConstantExpression(into);
                Close();
            }
            else
            {
                ConstantExpression(into, single: true);
            }
        }

        return count;
    }

    private byte[] Assemble()
    {
        var module = new ByteWriter();
        module.Bytes("\0asm"u8);
        module.Bytes([1, 0, 0, 0]);
        var content = new ByteWriter();

        void Write(int id, Section section)
        {
            if (section.Count == 0)
            {
                return;
            }

            content.Clear();
            content.Unsigned(section.Count);
            content.Bytes(section.Bytes.Span);
            module.Byte(id);
            module.Prefixed(content.Span);
        }

        void WriteNumber(int id, uint value)
        {
            content.Clear();
            content.Unsigned(value);
            module.Byte(id);
            module.Prefixed(content.Span);
        }

        Write(1, _typeSection);
        Write(2, _importSection);
        Write(3, _functionSection);
        Write(4, _tableSection);
        Write(5, _memorySection);
        Write(13, _tagSection);
        Write(6, _globalSection);
        Write(7, _exportSection);
        if (_start is { } start)
        {
            WriteNumber(8, start);
        }

        Write(9, _elementSection);
        if (_needsDataCount)
        {
            WriteNumber(12, _dataSection.Count);
        }

        Write(10, _codeSection);
        Write(11, _dataSection);
        return module.Span.ToArray();
    }

    private sealed class Section
    {
        public ByteWriter Bytes { get; } = new();

        public uint Count { get; set; }
    }

    private sealed class TypeInfo
    {
        public ValType[]? Parameters { get; set; }

        public ValType[] Results { get; set; } = [];

        public Space? Fields { get; set; }
    }

    // One index space: how many entries it has and which have names.
    private sealed class Space(string what)
    {
        private readonly Dictionary<string, uint> _names = new(StringComparer.Ordinal);

        public uint Count { get; private set; }

        public bool Contains(string name) => _names.ContainsKey(name);

        public void Add(ModuleEncoder encoder, string? name)
        {
            if (name is not null && !_names.TryAdd(name, Count))
            {
                throw encoder.Error($"duplicate {what} {name}");
            }

            Count++;
        }

        public uint Find(ModuleEncoder encoder, string name) =>
            _names.TryGetValue(name, out uint index) ? index : throw encoder.Error($"unknown {what} {name}");
    }
}

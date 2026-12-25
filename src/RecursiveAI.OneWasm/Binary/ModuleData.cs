using RecursiveAI.OneWasm.Types;
using RecursiveAI.OneWasm.Validation;

namespace RecursiveAI.OneWasm.Binary;

/// <summary>
/// A decoded module: the sections as compact arrays over the one copy of its bytes (replaced by a
/// longer one while the bytes still arrive). Index spaces (functions,
/// tables, memories, globals) list imports first. Nothing is built per function body beyond its range.
/// </summary>
internal sealed class ModuleData
{
    public ModuleData() => Elements = new ElementSegments(this, 0);

    public required byte[] Bytes { get; set; }

    /// <summary>The limits it was compiled with.</summary>
    public required WasmLimits Limits { get; init; }

    /// <summary>What it was allowed to use.</summary>
    public WasmFeatures Features { get; init; } = WasmFeatures.All;

    public TypeDefinition[] Types { get; set; } = [];

    public ImportEntry[] Imports { get; set; } = [];

    /// <summary>Index into <see cref="Types"/> for every function.</summary>
    public int[] FunctionTypes { get; set; } = [];

    public int ImportedFunctionCount { get; set; }

    public WasmTableType[] Tables { get; set; } = [];

    public int ImportedTableCount { get; set; }

    /// <summary>A defined table's initial element, or empty for null. Indexed like <see cref="Tables"/>.</summary>
    public ByteRange[] TableInitializers { get; set; } = [];

    public WasmMemoryType[] Memories
    {
        get;
        set
        {
            field = value;
            SharesMemory = Array.Exists(value, m => m.Shared);
        }
    } = [];

    /// <summary>
    /// Whether a memory of the module, defined or imported, is shared. Such a module is only interpreted, and its
    /// accesses are translated to ones that look up the memory's size.
    /// </summary>
    public bool SharesMemory { get; private set; }

    // 0 until asked, then 1 for no and 2 for yes: asked for each function compiled, and tables can be many.
    private int _severalOrWide;

    /// <summary>Whether the module has several memories, or a memory or table with 64-bit addresses.</summary>
    public bool HasSeveralOrWideAddresses
    {
        get
        {
            if (_severalOrWide == 0)
            {
                _severalOrWide = Memories.Length > 1 || System.Array.Exists(Memories, m => m.Is64)
                    || System.Array.Exists(Tables, t => t.Is64) ? 2 : 1;
            }

            return _severalOrWide == 2;
        }
    }

    public int ImportedMemoryCount { get; set; }

    public GlobalEntry[] Globals { get; set; } = [];

    public int ImportedGlobalCount { get; set; }

    /// <summary>Index into <see cref="Types"/> for every tag.</summary>
    public int[] Tags { get; set; } = [];

    public int ImportedTagCount { get; set; }

    private WasmTagType?[]? _tagTypes;

    /// <summary>
    /// The tag type of a function type: one object each, however many tags, imports and exports name it, so that
    /// a module cannot have its parameters copied once per entry.
    /// </summary>
    public WasmTagType TagType(int typeIndex)
    {
        WasmTagType?[] cache = _tagTypes
            ?? Interlocked.CompareExchange(ref _tagTypes, new WasmTagType?[Types.Length], null) ?? _tagTypes;
        return cache[typeIndex]
            ?? Interlocked.CompareExchange(ref cache[typeIndex], new WasmTagType(Types[typeIndex].Function!.Parameters.AsSpan()) { Definition = Types[typeIndex] }, null)
            ?? cache[typeIndex]!;
    }

    public ExportEntry[] Exports { get; set; } = [];

    /// <summary>The start function's index, or -1.</summary>
    public int StartFunction { get; set; } = -1;

    public ElementSegments Elements { get; set; }

    public DataSegment[] Data { get; set; } = [];

    /// <summary>
    /// One per defined function (index minus <see cref="ImportedFunctionCount"/>): the code entry without its
    /// size prefix, so local declarations first, then the expression.
    /// </summary>
    public ByteRange[] Bodies { get; set; } = [];

    public CustomEntry[] CustomSections { get; set; } = [];

    /// <summary>The data count section's value, or -1 without one.</summary>
    public int DataCount { get; set; } = -1;

    /// <summary>
    /// The walker of all constant expressions while the module is being read, which also counts the sections' items.
    /// </summary>
    public CodeWalker? ConstantWalker { get; set; }

    private bool[]? _declared;

    /// <summary>Whether <c>ref.func</c> in a body may name this function: it appears outside the bodies.</summary>
    public bool IsDeclaredFunction(int index) => _declared is not null && _declared[index];

    public void DeclareFunction(int index) => (_declared ??= new bool[FunctionTypes.Length])[index] = true;
}

internal readonly record struct ImportEntry(string Module, string Name, WasmExternType Type);

internal readonly record struct ExportEntry(string Name, WasmExternalKind Kind, int Index);

/// <summary>A global; <paramref name="Initializer"/> is a constant expression, empty for imports.</summary>
internal readonly record struct GlobalEntry(WasmGlobalType Type, ByteRange Initializer);

internal enum SegmentMode : byte
{
    Active,
    Passive,
    Declarative,
}

/// <summary>
/// An element segment. Exactly one of <paramref name="Functions"/> and <paramref name="Expressions"/> is
/// set. <paramref name="Table"/> and <paramref name="Offset"/> apply to active segments.
/// </summary>
// One element segment as decoded from the module's bytes: it has either function indices or expressions.
internal readonly record struct ElementSegment(
    SegmentMode Mode, WasmValueType Type, int Table, ByteRange Offset, int[]? Functions, ByteRange[]? Expressions);

// The element segments. A segment can be three bytes and a module can have millions, so only where each starts and
// its type are kept, and it is decoded again when a store instantiates the module.
internal sealed class ElementSegments(ModuleData module, int count)
{
    private readonly int[] _starts = new int[count];
    private readonly WasmValueType[] _types = new WasmValueType[count];

    public int Length => _starts.Length;

    // The entries of all passive segments, which an instance keeps.
    public long PassiveEntries { get; private set; }

    /// <summary>Reads a segment again, counting its entries on <paramref name="walker"/>.</summary>
    public ElementSegment Read(int index, CodeWalker walker) => ModuleParser.ReadElement(module, _starts[index], walker);

    public WasmValueType Type(int index) => _types[index];

    public void Add(int index, int start, in ElementSegment segment)
    {
        _starts[index] = start;
        _types[index] = segment.Type;
        if (segment.Mode == SegmentMode.Passive)
        {
            PassiveEntries += segment.Functions?.Length ?? segment.Expressions!.Length;
        }
    }
}

/// <summary>A data segment. <paramref name="Memory"/> and <paramref name="Offset"/> apply to active segments.</summary>
internal readonly record struct DataSegment(SegmentMode Mode, int Memory, ByteRange Offset, ByteRange Bytes);

internal readonly record struct CustomEntry(string Name, ByteRange Payload);

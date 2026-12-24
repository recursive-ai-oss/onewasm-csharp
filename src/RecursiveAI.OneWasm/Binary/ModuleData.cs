namespace RecursiveAI.OneWasm.Binary;

/// <summary>
/// A decoded module: the sections as compact arrays over the one copy of its bytes. Index spaces (functions,
/// tables, memories, globals) list imports first. Nothing is built per function body beyond its range.
/// </summary>
internal sealed class ModuleData
{
    public required byte[] Bytes { get; init; }

    /// <summary>The limits it was compiled with.</summary>
    public required WasmLimits Limits { get; init; }

    public WasmFunctionType[] Types { get; init; } = [];

    public ImportEntry[] Imports { get; init; } = [];

    /// <summary>Index into <see cref="Types"/> for every function.</summary>
    public int[] FunctionTypes { get; init; } = [];

    public int ImportedFunctionCount { get; init; }

    public WasmTableType[] Tables { get; init; } = [];

    public int ImportedTableCount { get; init; }

    public WasmMemoryType[] Memories { get; init; } = [];

    public int ImportedMemoryCount { get; init; }

    public GlobalEntry[] Globals { get; init; } = [];

    public int ImportedGlobalCount { get; init; }

    public ExportEntry[] Exports { get; init; } = [];

    /// <summary>The start function's index, or -1.</summary>
    public int StartFunction { get; init; } = -1;

    public ElementSegment[] Elements { get; init; } = [];

    public DataSegment[] Data { get; init; } = [];

    /// <summary>
    /// One per defined function (index minus <see cref="ImportedFunctionCount"/>): the code entry without its
    /// size prefix, so local declarations first, then the expression.
    /// </summary>
    public ByteRange[] Bodies { get; init; } = [];

    public CustomEntry[] CustomSections { get; init; } = [];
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
internal sealed record ElementSegment(
    SegmentMode Mode, WasmValueType Type, int Table, ByteRange Offset, int[]? Functions, ByteRange[]? Expressions);

/// <summary>A data segment. <paramref name="Memory"/> and <paramref name="Offset"/> apply to active segments.</summary>
internal readonly record struct DataSegment(SegmentMode Mode, int Memory, ByteRange Offset, ByteRange Bytes);

internal readonly record struct CustomEntry(string Name, ByteRange Payload);

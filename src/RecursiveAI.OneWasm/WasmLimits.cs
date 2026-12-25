namespace RecursiveAI.OneWasm;

/// <summary>
/// Bounds on what a module may make the engine do. The first group applies when a module is compiled, the
/// rest to a <see cref="WasmStore"/> while it runs. A module may also define at most 1,000,000 types, 10,000
/// fields in a structure or operands of an <c>array.new_fixed</c>, and chains of 63 supertypes. It may declare at
/// most 1,000,000 recursion groups, imports, exports, globals or tags each, 100,000 tables and data segments, 1,000,000 custom sections,
/// 10,000,000 element segments and entries in one segment, and a function body of at most 7,654,321 bytes (the
/// limits of the WebAssembly JavaScript Interface). Every count is checked before what it drives is allocated.
/// </summary>
public sealed record WasmLimits
{
    /// <summary>The limits used when none are given.</summary>
    public static WasmLimits Default { get; } = new();

    /// <summary>Largest module, in bytes. Default 256 MiB.</summary>
    public int MaxModuleSize { get; init; } = 256 << 20;

    /// <summary>Most functions in a module, imported and defined. Default 1,000,000.</summary>
    public int MaxFunctions { get; init; } = 1_000_000;

    /// <summary>Most parameters and locals in one function. Default 50,000.</summary>
    public int MaxLocals { get; init; } = 50_000;

    /// <summary>Most parameters, and most results, in one function type. Default 1,000.</summary>
    public int MaxParameters { get; init; } = 1_000;

    /// <summary>Most types a module may define.</summary>
    internal const int MaxTypes = 1_000_000;

    // Imports and definitions together, as in the JavaScript API's limits.
    internal const int MaxMemories = 100;

    /// <summary>Most fields in a structure type, and most operands of one <c>array.new_fixed</c>.</summary>
    internal const int MaxFields = 10_000;

    // The implementation-defined limits of the JavaScript Interface specification ("Implementation-defined
    // Limits"), for what has no setting of its own. Modules made for browsers keep within them.
    internal const int MaxRecursionGroups = 1_000_000;
    internal const int MaxImports = 1_000_000;
    internal const int MaxExports = 1_000_000;
    internal const int MaxGlobals = 1_000_000;
    internal const int MaxTags = 1_000_000;
    internal const int MaxTables = 100_000;
    internal const int MaxDataSegments = 100_000;

    // Every one is kept, and a list of tens of millions cannot be grown or copied within a stop. Real modules have a few.
    internal const int MaxCustomSections = 1_000_000;
    internal const int MaxElementSegments = 10_000_000;
    internal const int MaxElementEntries = 10_000_000;
    internal const int MaxFunctionBodySize = 7_654_321;

    /// <summary>Longest chain of supertypes above a type.</summary>
    internal const int MaxSubtypingDepth = 63;

    /// <summary>Most blocks open at once in one function. Default 65,536.</summary>
    public int MaxNestingDepth { get; init; } = 65_536;

    /// <summary>Most WebAssembly calls active at once in a store. Default 20,000.</summary>
    public int MaxCallDepth { get; init; } = 20_000;

    /// <summary>
    /// Most value slots (locals and operands of all active calls) in a store. Default 4,194,304. Exceeding it
    /// is reported as <see cref="WasmLimitKind.CallDepth"/>, also when compiling a function that alone needs more.
    /// </summary>
    public int MaxStackSlots { get; init; } = 4 << 20;

    /// <summary>
    /// Most bytes a store may hold in memories, tables, stacks, instances, functions, globals, function types,
    /// collected objects and translated code together, charged before each allocation. Default 2 GiB. Compiled
    /// code has an allowance of its own on top, an eighth of this, so that a module has the same room whether or
    /// not it is compiled; a function for which the allowance has no room stays interpreted.
    /// </summary>
    public long MaxStoreBytes { get; init; } = 2L << 30;

    /// <summary>
    /// Most bytes of address space a store reserves, beyond their initial sizes, for the shared memories it makes
    /// to grow into. A shared memory never moves, so what it may grow by is reserved when it is made: the system
    /// may count this as committed memory, though only pages in use take physical memory. A memory that gets less
    /// than its maximum refuses the growth beyond. Default null, and at most: half of
    /// <see cref="WasmSharedMemory.MaxProcessReserve"/>, which all stores share.
    /// </summary>
    public long? MaxSharedMemoryReserve { get; init; }

    /// <summary>Most elements in one table. Default 10,000,000.</summary>
    public int MaxTableElements { get; init; } = 10_000_000;

    /// <summary>
    /// The work a new store may do, in units: a call and a loop turn are one each, and so is every further hundred
    /// or so instructions; bulk operations, allocations and calls with many locals, parameters or results cost
    /// more. Instantiating a module costs work too: 8 units for each initializer and segment offset it evaluates,
    /// and a unit, and more by size, for each table and element segment. Default <see cref="long.MaxValue"/>, which
    /// in practice is no bound. A thread that stays blocked in <c>memory.atomic.wait32</c> or <c>wait64</c> uses a
    /// unit for every microsecond, counted in slices of 20 ms (a wait notified within the first uses none for its
    /// time), so a bounded budget also ends a wait with no timeout.
    /// </summary>
    public long MaxWork { get; init; } = long.MaxValue;

    /// <summary>
    /// Longest wall-clock time one call from the host may run, translating the functions it first calls included.
    /// The clock is read every 1,000 units of work (see <see cref="MaxWork"/>). Compiling a module is not limited by
    /// it. Default null, no bound.
    /// </summary>
    public TimeSpan? MaxExecutionTime { get; init; }
}

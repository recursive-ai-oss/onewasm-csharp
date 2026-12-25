using RecursiveAI.OneWasm.Runtime;
using RecursiveAI.OneWasm.Validation;

namespace RecursiveAI.OneWasm;

/// <summary>An export of an instance.</summary>
/// <param name="Name">The export's name.</param>
/// <param name="Value">The exported object.</param>
public sealed record WasmExport(string Name, WasmExtern Value);

/// <summary>An instantiated module.</summary>
public sealed class WasmInstance
{
    private readonly Dictionary<string, WasmExtern> _exportsByName = new(StringComparer.Ordinal);

    internal WasmInstance(WasmStore store, WasmModule module, Charge codeCharge)
    {
        Store = store;
        Module = module;
        CodeCharge = codeCharge;
        Binary.ModuleData data = module.Data;
        Functions = new WasmFunction[data.FunctionTypes.Length];
        Direct = new Delegate?[data.FunctionTypes.Length - data.ImportedFunctionCount];
        Tables = new WasmTable[data.Tables.Length];
        Memories = new WasmMemory[data.Memories.Length];
        Globals = new WasmGlobal[data.Globals.Length];
        Tags = new WasmTag[data.Tags.Length];
        Types = new RuntimeType?[data.Types.Length];
        ElementSegments = new object?[data.Elements.Length][];
        DroppedData = new bool[data.Data.Length];
    }

    // The index spaces of the module, imports first.
    internal readonly WasmFunction[] Functions;

    // For each function of its own, the method compiled code calls, once the instance has paid for it.
    internal readonly Delegate?[] Direct;

    internal WasmTable[] Tables { get; }

    internal readonly WasmGlobal[] Globals;

    internal readonly WasmTag[] Tags;

    internal WasmMemory[] Memories { get; }

    /// <summary>Memory 0, or null: the one that nearly every instruction uses.</summary>
    internal WasmMemory? Memory;

    internal Span<byte> MemoryBytes => Memory is null ? default : Memory.Span;

    /// <summary>The array of an ordinary memory, for compiled code; empty when the memory is shared.</summary>
    internal byte[] UnsharedBytes => Memory?.Bytes ?? [];

    /// <summary>For each structure and array type of the module, what its objects carry.</summary>
    internal RuntimeType?[] Types { get; }

    /// <summary>Each element segment's references; empty once dropped.</summary>
    internal object?[][] ElementSegments { get; }

    internal bool[] DroppedData { get; }

    /// <summary>What the instance, its functions and globals and their translations are charged to.</summary>
    internal Charge CodeCharge { get; }

    /// <summary>For each function whether it may pause, null when all may; once <see cref="PausesKnown"/>.</summary>
    internal bool[]? Pauses { get; set; }

    internal bool PausesKnown { get; set; }

    /// <summary>What it has paid for each way into compiled code that it uses or has asked for.</summary>
    internal Dictionary<Runtime.Compiled.CompiledUnit, long> CompiledCharges { get; } = [];

    /// <summary>The sum of those, made with the first.</summary>
    internal Charge? CompiledCharge { get; set; }

    internal void SetExports(WasmExport[] exports, CodeWalker walker)
    {
        Exports = Array.AsReadOnly(exports);

        // Sized at once: growing copies everything, between two looks for a stop.
        _exportsByName.EnsureCapacity(exports.Length);
        foreach (WasmExport export in exports)
        {
            walker.Count(CodeWalker.ItemSteps);
            _exportsByName[export.Name] = export.Value;
        }
    }

    /// <summary>The store it lives in.</summary>
    public WasmStore Store { get; }

    /// <summary>The module it was made from.</summary>
    public WasmModule Module { get; }

    /// <summary>The exports, in module order.</summary>
    public IReadOnlyList<WasmExport> Exports { get; private set; } = [];

    /// <summary>Looks an export up by name.</summary>
    public bool TryGetExport(string name, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out WasmExtern? value) =>
        _exportsByName.TryGetValue(name, out value);

    /// <summary>An exported function.</summary>
    /// <exception cref="ArgumentException">There is no function export of that name.</exception>
    public WasmFunction GetFunction(string name) => Get<WasmFunction>(name);

    /// <summary>An exported memory.</summary>
    /// <exception cref="ArgumentException">There is no memory export of that name.</exception>
    public WasmMemory GetMemory(string name) => Get<WasmMemory>(name);

    /// <summary>An exported table.</summary>
    /// <exception cref="ArgumentException">There is no table export of that name.</exception>
    public WasmTable GetTable(string name) => Get<WasmTable>(name);

    /// <summary>An exported global.</summary>
    /// <exception cref="ArgumentException">There is no global export of that name.</exception>
    public WasmGlobal GetGlobal(string name) => Get<WasmGlobal>(name);

    /// <summary>An exported tag.</summary>
    /// <exception cref="ArgumentException">There is no tag export of that name.</exception>
    public WasmTag GetTag(string name) => Get<WasmTag>(name);

    private T Get<T>(string name)
        where T : WasmExtern =>
        TryGetExport(name, out WasmExtern? value) && value is T typed
            ? typed
            : throw new ArgumentException($"No such export: {name}.", nameof(name));
}

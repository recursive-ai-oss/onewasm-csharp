namespace RecursiveAI.OneWasm;

/// <summary>Something that can be imported or exported: a function, table, memory, global or tag.</summary>
public abstract class WasmExtern
{
    private protected WasmExtern(WasmStore store) => Store = store;

    /// <summary>The store it belongs to.</summary>
    public WasmStore Store { get; }

    /// <summary>Its type now: a memory or table reports its current size as the minimum.</summary>
    public abstract WasmExternType Type { get; }
}

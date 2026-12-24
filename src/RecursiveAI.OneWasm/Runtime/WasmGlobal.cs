namespace RecursiveAI.OneWasm;

/// <summary>A global variable.</summary>
public sealed class WasmGlobal : WasmExtern
{
    internal WasmGlobal(WasmStore store, WasmGlobalType type)
        : base(store) => GlobalType = type;

    /// <summary>The value type and mutability.</summary>
    public WasmGlobalType GlobalType { get; }

    /// <inheritdoc/>
    public override WasmExternType Type => GlobalType;

    /// <summary>The current value.</summary>
    /// <exception cref="InvalidOperationException">Set on an immutable global.</exception>
    /// <exception cref="ArgumentException">Set to a value of another type or store.</exception>
    public WasmValue Value
    {
        get => throw new NotImplementedException();
        set => throw new NotImplementedException();
    }
}

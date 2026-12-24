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
        get => WasmValue.FromRaw(GlobalType.ValueType, Low, High, Reference);
        set
        {
            if (!GlobalType.Mutable)
            {
                throw new InvalidOperationException("The global is immutable.");
            }

            Store.CheckValue(value, GlobalType.ValueType, nameof(value));
            Low = value.RawLow;
            High = value.RawHigh;
            Reference = value.Reference;
        }
    }

    // The value as a frame slot holds it, for code to read and write without a WasmValue in between.
    // Fields: the compiler may leave a property's accessor as a call in a method as large as the interpreter's.
    internal ulong Low;

    internal ulong High;

    internal object? Reference;

    // Held so that the bytes charged for this global are not given back while it lives.
    internal Runtime.Charge? Charge { get; init; }
}

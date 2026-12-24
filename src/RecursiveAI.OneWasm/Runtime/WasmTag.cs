namespace RecursiveAI.OneWasm;

/// <summary>
/// Names a kind of exception. Two tags of the same type are still different tags: a handler matches the one
/// object it names.
/// </summary>
public sealed class WasmTag : WasmExtern
{
    internal WasmTag(WasmStore store, WasmTagType type)
        : base(store) => TagType = type;

    /// <summary>The types of the values its exceptions carry.</summary>
    public WasmTagType TagType { get; }

    /// <inheritdoc/>
    public override WasmExternType Type => TagType;
}

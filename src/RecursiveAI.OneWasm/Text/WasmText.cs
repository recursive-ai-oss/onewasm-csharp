namespace RecursiveAI.OneWasm.Text;

/// <summary>The WebAssembly text format (specification chapter "Text Format").</summary>
public static class WasmText
{
    /// <summary>
    /// Turns a module in the text format into the binary format. It checks syntax and names; the result still
    /// has to be validated by <see cref="WasmModule.Compile"/>.
    /// </summary>
    /// <param name="text">One module: <c>(module ...)</c>, or its fields alone.</param>
    /// <param name="limits">
    /// Bounds; <see cref="WasmLimits.Default"/> when null. <see cref="WasmLimits.MaxModuleSize"/> bounds the
    /// length of the text in characters and <see cref="WasmLimits.MaxNestingDepth"/> the instructions open at
    /// once, folded ones included.
    /// </param>
    /// <exception cref="WasmCompileException">
    /// The text is malformed. The offset counts characters; the message gives line and column.
    /// </exception>
    /// <exception cref="WasmLimitException">A limit was reached.</exception>
    public static byte[] ToBinary(string text, WasmLimits? limits = null) => ToBinary(text, limits, legacySegments: false);

    // Release 1.0 wrote the memory or table of a segment as a bare index where later releases have the
    // segment's own name. With legacySegments such text is accepted; its scripts need it.
    internal static byte[] ToBinary(string text, WasmLimits? limits, bool legacySegments)
    {
        ArgumentNullException.ThrowIfNull(text);
        limits ??= WasmLimits.Default;
        if (text.Length > limits.MaxModuleSize)
        {
            throw new WasmLimitException(WasmLimitKind.ModuleSize, "The module text is too long.");
        }

        try
        {
            return new ModuleEncoder(text, limits, legacySegments).Encode();
        }
        catch (OutOfMemoryException)
        {
            throw new WasmLimitException(WasmLimitKind.Memory, "Out of memory while reading the module text.");
        }
    }
}

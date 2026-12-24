namespace RecursiveAI.OneWasm.Text;

/// <summary>The WebAssembly text format (specification chapter "Text Format").</summary>
public static class WasmText
{
    /// <summary>
    /// Turns a module in the text format into the binary format. It checks syntax and names; the result still
    /// has to be validated by <see cref="WasmModule.Compile"/>.
    /// </summary>
    /// <param name="text">One module.</param>
    /// <param name="limits">Bounds on size and nesting; <see cref="WasmLimits.Default"/> when null.</param>
    /// <exception cref="WasmCompileException">The text is malformed; the offset counts characters.</exception>
    /// <exception cref="WasmLimitException">A limit was reached.</exception>
    public static byte[] ToBinary(string text, WasmLimits? limits = null) => throw new NotImplementedException();
}

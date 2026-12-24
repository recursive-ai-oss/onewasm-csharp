namespace RecursiveAI.OneWasm;

/// <summary>
/// Which way a <see cref="WasmStore"/> runs code. Every choice gives the same results, traps, limits and work
/// counts; they differ in speed. Where the runtime cannot generate code (NativeAOT, for one), all of them
/// interpret.
/// </summary>
public enum WasmExecutionMode
{
    /// <summary>Interpret, and compile functions and loops that turn out to be hot on a background thread.</summary>
    Auto,

    /// <summary>Interpret only.</summary>
    InterpreterOnly,

    /// <summary>
    /// Compile each function at its first call, on the calling thread. Very large functions are still
    /// interpreted, as are calls made when the host stack is running low.
    /// </summary>
    Eager,
}

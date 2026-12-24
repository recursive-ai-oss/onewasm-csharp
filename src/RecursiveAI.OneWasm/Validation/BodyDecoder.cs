using RecursiveAI.OneWasm.Binary;

namespace RecursiveAI.OneWasm.Validation;

/// <summary>
/// The one reader of code. It validates (specification chapter "Validation") as it walks and reports to a
/// sink; validating alone, translating and compiling differ only in the sink.
/// </summary>
internal static class BodyDecoder
{
    /// <summary>Walks the body of a defined function.</summary>
    /// <param name="module">The module.</param>
    /// <param name="functionIndex">Its index in the function index space (imports first).</param>
    /// <param name="sink">What to report to.</param>
    public static void Decode<TSink>(ModuleData module, int functionIndex, ref TSink sink)
        where TSink : struct, IBodySink =>
        throw new NotImplementedException();

    /// <summary>
    /// Walks a constant expression (a global's initializer, a segment's offset or element) that must give one
    /// value of <paramref name="type"/>. It reports like a body without locals: <c>BeginBody</c> with function
    /// index -1, the instructions, <c>End</c> at depth 0 with the value at slot 0, <c>EndBody</c>.
    /// </summary>
    public static void DecodeConstant<TSink>(ModuleData module, ByteRange expression, WasmValueType type, ref TSink sink)
        where TSink : struct, IBodySink =>
        throw new NotImplementedException();
}

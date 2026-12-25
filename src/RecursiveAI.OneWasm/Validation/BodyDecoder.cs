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
    /// <param name="poll">Called every so often, to stop the walk by throwing.</param>
    public static void Decode<TSink>(ModuleData module, int functionIndex, ref TSink sink, Action? poll = null)
        where TSink : struct, IBodySink =>
        new CodeWalker(module).Body(functionIndex, ref sink, default, poll);

    /// <summary>
    /// Walks a constant expression (a global's initializer, a segment's offset or element) that must give one
    /// value of <paramref name="type"/> and may read the first <paramref name="globals"/> globals. It reports like a
    /// body without locals: <c>BeginBody</c> with function index -1, the instructions, <c>End</c> at depth 0 with
    /// the value at slot 0, <c>EndBody</c>. Returns the position after the expression.
    /// </summary>
    public static int ReadConstant<TSink>(
        ModuleData module, int start, int end, WasmValueType type, int globals, ref TSink sink, Action? poll = null)
        where TSink : struct, IBodySink
    {
        CodeWalker? walker = module.ConstantWalker;
        walker?.CountExpression();

        // Nearly every data segment's offset is one i32.const, and there can be a great many of them: read without
        // the stacks a walker needs.
        if (type == WasmValueType.I32)
        {
            var reader = new Reader(module.Bytes, start, end);
            if (!reader.AtEnd && reader.Byte() == (byte)Opcode.I32Const)
            {
                uint value = (uint)reader.S32();
                if (!reader.AtEnd && reader.Byte() == (byte)Opcode.End)
                {
                    sink.Instruction(new InstructionInfo { Opcode = Opcode.I32Const, Offset = start, Top = 0, Value = value });
                    return reader.Position;
                }
            }
        }

        if (walker is null)
        {
            walker = new CodeWalker(module);
            walker.StopWith(poll, default);
        }

        return walker.Constant(start, end, type, globals, ref sink);
    }
}

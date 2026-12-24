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
        new CodeWalker(module).Body(functionIndex, ref sink, default);

    /// <summary>
    /// Walks a constant expression (a global's initializer, a segment's offset or element) that must give one
    /// value of <paramref name="type"/>. It reports like a body without locals: <c>BeginBody</c> with function
    /// index -1, the instructions, <c>End</c> at depth 0 with the value at slot 0, <c>EndBody</c>.
    /// </summary>
    public static void DecodeConstant<TSink>(ModuleData module, ByteRange expression, WasmValueType type, ref TSink sink)
        where TSink : struct, IBodySink =>
        ReadConstant(module, expression.Offset, expression.Offset + expression.Length, type, ref sink);

    /// <summary><see cref="DecodeConstant"/> where only the start is known; returns the position after it.</summary>
    public static int ReadConstant<TSink>(ModuleData module, int start, int end, WasmValueType type, ref TSink sink)
        where TSink : struct, IBodySink
    {
        var reader = new Reader(module.Bytes, start, end);
        WasmFunctionType signature = new([], [type]);
        sink.BeginBody(new BodyInfo
        {
            FunctionIndex = -1,
            Type = signature,
            Locals = [],
            LocalSlots = [],
            OperandBase = 0,
        });
        int values = 0;
        WasmValueType actual = default;
        while (true)
        {
            int offset = reader.Position;
            var opcode = (Opcode)reader.Byte();
            if (opcode == Opcode.End)
            {
                break;
            }

            int index = 0;
            ulong value = 0;
            ulong high = 0;
            if ((int)opcode == 0xFD)
            {
                uint extended = reader.U32();
                opcode = extended == 0x0C ? Opcode.V128Const : throw Reader.Error("constant expression required", offset);
            }

            switch (opcode)
            {
                case Opcode.I32Const:
                    value = (uint)reader.S32();
                    actual = WasmValueType.I32;
                    break;
                case Opcode.I64Const:
                    value = (ulong)reader.S64();
                    actual = WasmValueType.I64;
                    break;
                case Opcode.F32Const:
                    value = reader.Fixed32();
                    actual = WasmValueType.F32;
                    break;
                case Opcode.F64Const:
                    value = reader.Fixed64();
                    actual = WasmValueType.F64;
                    break;
                case Opcode.V128Const:
                    value = reader.Fixed64();
                    high = reader.Fixed64();
                    actual = WasmValueType.V128;
                    break;
                case Opcode.RefNull:
                    actual = reader.ReferenceType();
                    break;
                case Opcode.RefFunc:
                    uint function = reader.U32();
                    if (function >= (uint)module.FunctionTypes.Length)
                    {
                        throw Reader.Error("unknown function", offset);
                    }

                    index = (int)function;
                    actual = WasmValueType.FuncRef;
                    break;
                case Opcode.GlobalGet:
                    // Only an imported global has a value this early.
                    uint global = reader.U32();
                    if (global >= (uint)module.ImportedGlobalCount)
                    {
                        throw Reader.Error("unknown global", offset);
                    }

                    if (module.Globals[global].Type.Mutable)
                    {
                        throw Reader.Error("constant expression required", offset);
                    }

                    index = (int)global;
                    actual = module.Globals[global].Type.ValueType;
                    break;
                default:
                    throw Reader.Error("constant expression required", offset);
            }

            if (++values > 1)
            {
                throw Reader.Error("type mismatch", offset);
            }

            sink.Instruction(new InstructionInfo
            {
                Opcode = opcode,
                Offset = offset,
                Top = 0,
                ValueType = actual,
                Index = index,
                Value = value,
                High = high,
            });
        }

        if (values != 1 || actual != type)
        {
            throw Reader.Error("type mismatch", start);
        }

        sink.End(new BlockInfo
        {
            Kind = LabelKind.Function,
            Depth = 0,
            BaseSlot = 0,
            Parameters = [],
            Results = signature.Results.AsSpan(),
            FallsThrough = true,
        });
        sink.EndBody(1);
        return reader.Position;
    }
}

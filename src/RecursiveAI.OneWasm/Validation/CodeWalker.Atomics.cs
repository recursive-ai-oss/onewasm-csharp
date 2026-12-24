using RecursiveAI.OneWasm.Binary;

namespace RecursiveAI.OneWasm.Validation;

// Atomic instructions (threads proposal, "Validation"): a memory argument of exactly the natural alignment, and
// operand types that follow from the number.
internal sealed partial class CodeWalker
{
    private void Atomic<TSink>(ref TSink sink, int code, int offset, bool live, int top)
        where TSink : struct, IBodySink
    {
        int number = code & 0xFFFF;
        ulong value = 0;
        if (number == AtomicCodes.Fence)
        {
            if (_reader.Byte() != 0)
            {
                throw _reader.Error("zero byte expected");
            }
        }
        else
        {
            int width = AtomicCodes.Width(number);
            uint alignment = _reader.U32();
            value = _reader.U32();
            RequireMemory();
            if (alignment >= 4 || 1 << (int)alignment != width)
            {
                throw _reader.Error("atomic alignment must be natural");
            }

            AtomicOperands(number);
        }

        if (live)
        {
            sink.Instruction(new InstructionInfo { Opcode = (Opcode)code, Offset = offset, Top = top, Value = value });
        }
    }

    // Pops the operands, last first, and pushes the result.
    private void AtomicOperands(int number)
    {
        AtomicKind kind = AtomicCodes.Kind(number);
        if (kind is AtomicKind.Wait or AtomicKind.Notify)
        {
            if (kind == AtomicKind.Wait)
            {
                Pop(WasmValueType.I64);
                Pop(number == AtomicCodes.Wait64 ? WasmValueType.I64 : WasmValueType.I32);
            }
            else
            {
                Pop(WasmValueType.I32);
            }

            Pop(WasmValueType.I32);
            Push(WasmValueType.I32);
            return;
        }

        WasmValueType type = AtomicCodes.Is64(number) ? WasmValueType.I64 : WasmValueType.I32;
        if (kind != AtomicKind.Load)
        {
            Pop(type);
        }

        if (kind == AtomicKind.CompareExchange)
        {
            Pop(type);
        }

        Pop(WasmValueType.I32);
        if (kind != AtomicKind.Store)
        {
            Push(type);
        }
    }
}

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
        int memory = 0;
        if (number == AtomicCodes.Fence)
        {
            if (_reader.Byte() != 0)
            {
                throw _reader.Error("zero byte expected");
            }
        }
        else
        {
            int natural = System.Numerics.BitOperations.Log2((uint)AtomicCodes.Width(number));
            value = MemoryArgument(natural, out memory, out WasmValueType address, atomic: true);
            AtomicOperands(number, address);
        }

        if (live)
        {
            sink.Instruction(new InstructionInfo { Opcode = (Opcode)code, Offset = offset, Top = top, Index = memory, Value = value });
        }
    }

    // Pops the operands, last first, and pushes the result.
    private void AtomicOperands(int number, WasmValueType address)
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

            Pop(address);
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

        Pop(address);
        if (kind != AtomicKind.Store)
        {
            Push(type);
        }
    }
}

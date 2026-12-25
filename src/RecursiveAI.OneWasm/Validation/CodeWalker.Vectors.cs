using System.Runtime.CompilerServices;
using RecursiveAI.OneWasm.Binary;
using RecursiveAI.OneWasm.Vectors;

namespace RecursiveAI.OneWasm.Validation;

// Vector instructions: the table says what each takes, gives and has after its opcode.
internal sealed partial class CodeWalker
{
    [MethodImpl(Optimized)]
    private void Vector<TSink>(ref TSink sink, int code, int offset, bool live, int top)
        where TSink : struct, IBodySink
    {
        VectorInstruction vector = VectorTable.Get(code & 0xFFFF);
        int index = 0;
        int lane = 0;
        ulong value = 0;
        ulong high = 0;
        WasmValueType address = default;
        switch (vector.Shape)
        {
            case VectorShape.Load or VectorShape.Store:
                value = MemoryArgument(vector.Align, out index, out address);
                break;
            case VectorShape.LoadLane or VectorShape.StoreLane:
                value = MemoryArgument(vector.Align, out index, out address);
                lane = LaneIndex(vector.Lanes);
                break;
            case VectorShape.Extract or VectorShape.Replace:
                lane = LaneIndex(vector.Lanes);
                break;
            case VectorShape.Const or VectorShape.Shuffle:
                index = _reader.Position;
                value = _reader.Fixed64();
                high = _reader.Fixed64();

                // Each of a shuffle's indexes is below 32.
                if (vector.Shape == VectorShape.Shuffle && ((value | high) & 0xE0E0_E0E0_E0E0_E0E0) != 0)
                {
                    throw Reader.Error("invalid lane index", index);
                }

                break;
        }

        if (address == WasmValueType.I64)
        {
            // The table lists a memory instruction's operands for a 32-bit address, which is the first.
            if (vector.Parameters.Length == 2)
            {
                Pop(WasmValueType.V128);
            }

            Pop(address);
        }
        else
        {
            Pop(vector.Parameters);
        }

        if (vector.Result != default)
        {
            Push(vector.Result);
        }

        if (live)
        {
            sink.Instruction(new InstructionInfo
            {
                Opcode = (Opcode)code,
                Offset = offset,
                Top = top,
                Index = index,
                Index2 = lane,
                Value = value,
                High = high,
            });
        }
    }

    [MethodImpl(Optimized)]
    private int LaneIndex(int lanes)
    {
        int lane = _reader.Byte();
        return lane < lanes ? lane : throw _reader.Error("invalid lane index");
    }
}

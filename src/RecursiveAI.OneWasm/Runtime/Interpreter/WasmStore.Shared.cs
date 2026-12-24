using System.Buffers.Binary;
using RecursiveAI.OneWasm.Runtime;
using RecursiveAI.OneWasm.Runtime.Interpreter;

namespace RecursiveAI.OneWasm;

/// <content>The interpreter's plain accesses to a shared memory, away from the dispatch loop.</content>
public sealed partial class WasmStore
{
    // The memory of the next access, which SharedSelect sets and the access puts back to 0.
    private int _selectedMemory;

    // The operands are those of the ordinary instructions: see Op. The size is read once for each access, as
    // another thread may raise it at any time, and the span ends there.
    private void SharedAccess(WasmInstance instance, in Instruction instruction, Span<ulong> f)
    {
        if (instruction.Op == Op.SharedSelect)
        {
            _selectedMemory = instruction.A;
            return;
        }

        int index = instruction.Op == Op.SharedMemorySize ? instruction.B : _selectedMemory;
        _selectedMemory = 0;
        Span<byte> memory = instance.Memories[index].Span;
        int a = instruction.A;
        int b = instruction.B;
        int c = instruction.C;
        switch (instruction.Op)
        {
            case Op.SharedLoad8S:
                f[a] = (ulong)(sbyte)At(memory, f[b], c, 1)[0];
                break;
            case Op.SharedLoad8U:
                f[a] = At(memory, f[b], c, 1)[0];
                break;
            case Op.SharedLoad16S:
                f[a] = (ulong)BinaryPrimitives.ReadInt16LittleEndian(At(memory, f[b], c, 2));
                break;
            case Op.SharedLoad16U:
                f[a] = BinaryPrimitives.ReadUInt16LittleEndian(At(memory, f[b], c, 2));
                break;
            case Op.SharedLoad32:
                f[a] = BinaryPrimitives.ReadUInt32LittleEndian(At(memory, f[b], c, 4));
                break;
            case Op.SharedLoad32S:
                f[a] = (ulong)BinaryPrimitives.ReadInt32LittleEndian(At(memory, f[b], c, 4));
                break;
            case Op.SharedLoad64:
                f[a] = BinaryPrimitives.ReadUInt64LittleEndian(At(memory, f[b], c, 8));
                break;
            case Op.SharedStore8:
                At(memory, f[a], c, 1)[0] = (byte)f[b];
                break;
            case Op.SharedStore16:
                BinaryPrimitives.WriteUInt16LittleEndian(At(memory, f[a], c, 2), (ushort)f[b]);
                break;
            case Op.SharedStore32:
                BinaryPrimitives.WriteUInt32LittleEndian(At(memory, f[a], c, 4), (uint)f[b]);
                break;
            case Op.SharedStore64:
                BinaryPrimitives.WriteUInt64LittleEndian(At(memory, f[a], c, 8), f[b]);
                break;
            default:
                f[a] = (uint)(memory.Length / WasmMemory.PageSize);
                break;
        }
    }

    // The bytes an access touches, or the trap. The sum of two 32-bit numbers cannot overflow 64 bits.
    private static Span<byte> At(Span<byte> memory, ulong address, int offset, int size)
    {
        ulong start = (ulong)(uint)address + (uint)offset;
        if (start + (uint)size > (ulong)memory.Length)
        {
            Traps.Throw(WasmTrapKind.MemoryOutOfBounds);
        }

        return memory.Slice((int)start, size);
    }
}

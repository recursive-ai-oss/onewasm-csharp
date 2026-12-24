using System.Runtime.Intrinsics;
using RecursiveAI.OneWasm.Runtime;
using RecursiveAI.OneWasm.Runtime.Interpreter;
using RecursiveAI.OneWasm.Vectors;
using V = System.Runtime.Intrinsics.Vector128<byte>;

namespace RecursiveAI.OneWasm;

/// <content>The interpreter's vector instructions, away from the dispatch loop.</content>
public sealed partial class WasmStore
{
    // A is the slot of the first operand and of the result; B is the table's code with the lane above it and the
    // memory above that; C is
    // the memory offset, or for a shuffle where its 16 indexes are in the module.
    private void Vector(WasmInstance instance, in Instruction instruction, int fp)
    {
        VectorInstruction vector = VectorTable.Get(instruction.B & 0xFFFF);
        int lane = (instruction.B >> 16) & 0xFF;
        int memory = instruction.B >>> 24;
        Span<ulong> slots = _stack.AsSpan(fp + instruction.A);
        switch (vector.Shape)
        {
            case VectorShape.Unary:
                Store(slots, ((Func<V, V>)vector.Operation!)(Load(slots, 0)));
                break;
            case VectorShape.Binary:
                Store(slots, ((Func<V, V, V>)vector.Operation!)(Load(slots, 0), Load(slots, 2)));
                break;
            case VectorShape.Ternary:
                Store(slots, ((Func<V, V, V, V>)vector.Operation!)(Load(slots, 0), Load(slots, 2), Load(slots, 4)));
                break;
            case VectorShape.Test:
                slots[0] = (uint)((Func<V, int>)vector.Operation!)(Load(slots, 0));
                break;
            case VectorShape.Shift:
                Store(slots, ((Func<V, int, V>)vector.Operation!)(Load(slots, 0), (int)slots[2]));
                break;
            case VectorShape.Splat:
                Store(slots, ((Func<ulong, V>)vector.Operation!)(slots[0]));
                break;
            case VectorShape.Extract:
                slots[0] = ((Func<V, int, ulong>)vector.Operation!)(Load(slots, 0), lane);
                break;
            case VectorShape.Replace:
                Store(slots, ((Func<V, int, ulong, V>)vector.Operation!)(Load(slots, 0), lane, slots[2]));
                break;
            case VectorShape.Shuffle:
                {
                    var indexes = Vector128.Create(new ReadOnlySpan<byte>(instance.Module.Data.Bytes, instruction.C, 16));

                    // Each index picks from one input; for the other it is out of range and gives 0.
                    Store(slots, Vector128.Shuffle(Load(slots, 0), indexes)
                        | Vector128.Shuffle(Load(slots, 2), indexes - Vector128.Create((byte)16)));
                    break;
                }

            case VectorShape.Load:
                {
                    Span<byte> access = Access(instance, memory, (uint)slots[0], instruction.C, 1 << vector.Align);
                    Span<byte> bytes = stackalloc byte[16];
                    bytes.Clear();
                    access.CopyTo(bytes);
                    Store(slots, ((Func<V, V>)vector.Operation!)(Vector128.Create((ReadOnlySpan<byte>)bytes)));
                    break;
                }

            case VectorShape.Store:
                Load(slots, 1).CopyTo(Access(instance, memory, (uint)slots[0], instruction.C, 16));
                break;
            case VectorShape.LoadLane:
                {
                    int size = 1 << vector.Align;
                    Span<byte> access = Access(instance, memory, (uint)slots[0], instruction.C, size);
                    Span<byte> bytes = stackalloc byte[16];
                    Load(slots, 1).CopyTo(bytes);
                    access.CopyTo(bytes[(lane * size)..]);
                    Store(slots, Vector128.Create((ReadOnlySpan<byte>)bytes));
                    break;
                }

            case VectorShape.StoreLane:
                {
                    int size = 1 << vector.Align;
                    Span<byte> access = Access(instance, memory, (uint)slots[0], instruction.C, size);
                    Span<byte> bytes = stackalloc byte[16];
                    Load(slots, 1).CopyTo(bytes);
                    bytes.Slice(lane * size, size).CopyTo(access);
                    break;
                }

            default:
                throw new InvalidOperationException($"No such vector operation: {vector.Name}.");
        }

        static V Load(Span<ulong> slots, int at) => Vector128.Create(slots[at], slots[at + 1]).AsByte();

        static void Store(Span<ulong> slots, V value)
        {
            Vector128<ulong> halves = value.AsUInt64();
            slots[0] = halves.GetElement(0);
            slots[1] = halves.GetElement(1);
        }
    }

    // The bytes an access touches, or the trap. The sum of two 32-bit numbers cannot overflow 64 bits.
    private static Span<byte> Access(WasmInstance instance, int index, uint address, int offset, int size)
    {
        Span<byte> memory = index == 0 ? instance.MemoryBytes : instance.Memories[index].Span;
        ulong start = (ulong)address + (uint)offset;
        if (start + (uint)size > (ulong)memory.Length)
        {
            Traps.Throw(WasmTrapKind.MemoryOutOfBounds);
        }

        return memory.Slice((int)start, size);
    }
}

using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using V = System.Runtime.Intrinsics.Vector128<byte>;

namespace RecursiveAI.OneWasm.Runtime.Compiled;

/// <summary>
/// What compiled code calls for vectors besides the computations of <see cref="Vectors.VectorMath"/>: memory
/// accesses, constants and the moves between vectors, slots and scalars. An access checks all the bytes it
/// touches before it reads or writes any of them (specification section "Memory Instructions").
/// </summary>
internal static class VectorOperations
{
    private const MethodImplOptions Inline = MethodImplOptions.AggressiveInlining;

    // Zero, which the JIT cannot know it is. Adding it keeps a narrow load from being folded into what uses its
    // value: .NET 10 on x64 can turn a byte or 16-bit load whose value is reinterpreted into a 4-byte load,
    // which reads past the end of the memory. It also keeps NaN constants from being folded into float
    // instructions, which might change their bits.
    private static int Opaque { get; set; }

    [MethodImpl(Inline)]
    private static Span<byte> At(in Span<byte> memory, int address, uint offset, int size)
    {
        ulong effective = (ulong)(uint)address + offset;
        if (effective + (uint)size > (ulong)memory.Length)
        {
            Traps.Throw(WasmTrapKind.MemoryOutOfBounds);
        }

        return memory.Slice((int)effective, size);
    }

    [MethodImpl(Inline)]
    private static byte Byte(in Span<byte> memory, int address, uint offset) => (byte)(At(memory, address, offset, 1)[0] + Opaque);

    [MethodImpl(Inline)]
    private static ushort Short(in Span<byte> memory, int address, uint offset) =>
        (ushort)(BinaryPrimitives.ReadUInt16LittleEndian(At(memory, address, offset, 2)) + Opaque);

    // Loads: the bytes read, the rest zero.
    [MethodImpl(Inline)]
    public static V Load1(in Span<byte> m, int a, uint o) => Vector128.CreateScalar((uint)Byte(m, a, o)).AsByte();

    [MethodImpl(Inline)]
    public static V Load2(in Span<byte> m, int a, uint o) => Vector128.CreateScalar((uint)Short(m, a, o)).AsByte();

    [MethodImpl(Inline)]
    public static V Load4(in Span<byte> m, int a, uint o) =>
        Vector128.CreateScalar(BinaryPrimitives.ReadUInt32LittleEndian(At(m, a, o, 4))).AsByte();

    [MethodImpl(Inline)]
    public static V Load8(in Span<byte> m, int a, uint o) =>
        Vector128.CreateScalar(BinaryPrimitives.ReadUInt64LittleEndian(At(m, a, o, 8))).AsByte();

    [MethodImpl(Inline)]
    public static V Load16(in Span<byte> m, int a, uint o) => Vector128.Create((ReadOnlySpan<byte>)At(m, a, o, 16));

    [MethodImpl(Inline)]
    public static void Store16(in Span<byte> m, int a, uint o, V value) => value.CopyTo(At(m, a, o, 16));

    [MethodImpl(Inline)]
    public static V LoadLane1(in Span<byte> m, int a, uint o, V value, int lane) => value.WithElement(lane, Byte(m, a, o));

    [MethodImpl(Inline)]
    public static V LoadLane2(in Span<byte> m, int a, uint o, V value, int lane) =>
        value.AsUInt16().WithElement(lane, Short(m, a, o)).AsByte();

    [MethodImpl(Inline)]
    public static V LoadLane4(in Span<byte> m, int a, uint o, V value, int lane) =>
        value.AsUInt32().WithElement(lane, BinaryPrimitives.ReadUInt32LittleEndian(At(m, a, o, 4))).AsByte();

    [MethodImpl(Inline)]
    public static V LoadLane8(in Span<byte> m, int a, uint o, V value, int lane) =>
        value.AsUInt64().WithElement(lane, BinaryPrimitives.ReadUInt64LittleEndian(At(m, a, o, 8))).AsByte();

    [MethodImpl(Inline)]
    public static void StoreLane1(in Span<byte> m, int a, uint o, V value, int lane) => At(m, a, o, 1)[0] = value.GetElement(lane);

    [MethodImpl(Inline)]
    public static void StoreLane2(in Span<byte> m, int a, uint o, V value, int lane) =>
        BinaryPrimitives.WriteUInt16LittleEndian(At(m, a, o, 2), value.AsUInt16().GetElement(lane));

    [MethodImpl(Inline)]
    public static void StoreLane4(in Span<byte> m, int a, uint o, V value, int lane) =>
        BinaryPrimitives.WriteUInt32LittleEndian(At(m, a, o, 4), value.AsUInt32().GetElement(lane));

    [MethodImpl(Inline)]
    public static void StoreLane8(in Span<byte> m, int a, uint o, V value, int lane) =>
        BinaryPrimitives.WriteUInt64LittleEndian(At(m, a, o, 8), value.AsUInt64().GetElement(lane));

    // A vector from its halves, as slots, globals and constants hold it.
    [MethodImpl(Inline)]
    public static V Join(long low, long high) => Vector128.Create((ulong)low, (ulong)high).AsByte();

    [MethodImpl(Inline)]
    public static V JoinOpaque(long low, long high) => Join(low + Opaque, high + Opaque);

    [MethodImpl(Inline)]
    public static long Low(V value) => (long)value.AsUInt64().GetElement(0);

    [MethodImpl(Inline)]
    public static long High(V value) => (long)value.AsUInt64().GetElement(1);

    // Each index picks from one input; for the other it is out of range and gives 0.
    [MethodImpl(Inline)]
    public static V Shuffle(V a, V b, V indexesInA, V indexesInB) =>
        Vector128.Shuffle(a, indexesInA) | Vector128.Shuffle(b, indexesInB);

    [MethodImpl(Inline)]
    public static void SetGlobal(WasmGlobal global, V value)
    {
        global.Low = (ulong)Low(value);
        global.High = (ulong)High(value);
    }

    // A scalar operand as the bits a slot would hold, which is how the computations take it.
    [MethodImpl(Inline)]
    public static ulong Bits32(int value) => (uint)(value + Opaque);

    [MethodImpl(Inline)]
    public static ulong Bits64(long value) => (ulong)(value + Opaque);
}

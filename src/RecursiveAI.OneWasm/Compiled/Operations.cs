using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace RecursiveAI.OneWasm.Runtime.Compiled;

/// <summary>
/// The instructions compiled code does by calling .NET, one method per opcode and named after it, so that the
/// signature is the instruction's type. Each is the same expression the interpreter evaluates, which is what
/// keeps the two tiers' results and NaN bits alike. The JIT inlines them.
/// </summary>
internal static class Operations
{
    private const MethodImplOptions Inline = MethodImplOptions.AggressiveInlining;

    // Zero, which the JIT cannot know it is. Adding it works around two faults of .NET 10 on x64:
    // - the result of a rotation by a constant is tested for zero with flags that the rotation does not set;
    // - a byte or 16-bit load whose value is reinterpreted as a float becomes a 4-byte float load, which reads
    //   the bytes beyond it, past the end of the memory if it is the last one.
    private static int Opaque { get; set; }

    // Every float result that is a NaN is the canonical one. Both constants are quiet NaNs, which keep their
    // bits wherever the JIT carries them.
    [MethodImpl(Inline)]
    private static float C(float value) => float.IsNaN(value) ? BitConverter.UInt32BitsToSingle(0x7FC0_0000) : value;

    [MethodImpl(Inline)]
    private static double C(double value) => double.IsNaN(value) ? BitConverter.UInt64BitsToDouble(0x7FF8_0000_0000_0000) : value;

    // NaN constants go through a call the JIT does not see into: folding one could quiet a signalling NaN.
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static float SingleFromBits(int bits) => BitConverter.Int32BitsToSingle(bits);

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static double DoubleFromBits(long bits) => BitConverter.Int64BitsToDouble(bits);

    // A compiled function holds this in a local, and takes it again after anything that can grow the memory or run
    // the host's code. Its length is the memory's size, which the array may be longer than. It is filled and read
    // by its address: a span passed or returned would be copied to the frame by unoptimised code.
    [MethodImpl(Inline)]
    public static void View(WasmMemory memory, out Span<byte> view) => view = memory.View;

    [MethodImpl(Inline)]
    public static int Pages(in Span<byte> memory) => memory.Length / WasmMemory.PageSize;

    // Memory: little-endian, the address and offset added without wrapping.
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
    private static int Index(in Span<byte> memory, int address, uint offset)
    {
        ulong effective = (ulong)(uint)address + offset;
        if (effective >= (ulong)memory.Length)
        {
            Traps.Throw(WasmTrapKind.MemoryOutOfBounds);
        }

        return (int)effective;
    }

    [MethodImpl(Inline)] public static int I32Load(in Span<byte> m, int a, uint o) => BinaryPrimitives.ReadInt32LittleEndian(At(m, a, o, 4));
    [MethodImpl(Inline)] public static long I64Load(in Span<byte> m, int a, uint o) => BinaryPrimitives.ReadInt64LittleEndian(At(m, a, o, 8));
    [MethodImpl(Inline)] public static float F32Load(in Span<byte> m, int a, uint o) => BinaryPrimitives.ReadSingleLittleEndian(At(m, a, o, 4));
    [MethodImpl(Inline)] public static double F64Load(in Span<byte> m, int a, uint o) => BinaryPrimitives.ReadDoubleLittleEndian(At(m, a, o, 8));
    [MethodImpl(Inline)] public static int I32Load8S(in Span<byte> m, int a, uint o) => (sbyte)m[Index(m, a, o)];
    [MethodImpl(Inline)] public static int I32Load8U(in Span<byte> m, int a, uint o) => m[Index(m, a, o)];
    [MethodImpl(Inline)] public static int I32Load16S(in Span<byte> m, int a, uint o) => BinaryPrimitives.ReadInt16LittleEndian(At(m, a, o, 2));
    [MethodImpl(Inline)] public static int I32Load16U(in Span<byte> m, int a, uint o) => BinaryPrimitives.ReadUInt16LittleEndian(At(m, a, o, 2));
    [MethodImpl(Inline)] public static long I64Load8S(in Span<byte> m, int a, uint o) => (sbyte)m[Index(m, a, o)];
    [MethodImpl(Inline)] public static long I64Load8U(in Span<byte> m, int a, uint o) => m[Index(m, a, o)];
    [MethodImpl(Inline)] public static long I64Load16S(in Span<byte> m, int a, uint o) => BinaryPrimitives.ReadInt16LittleEndian(At(m, a, o, 2));
    [MethodImpl(Inline)] public static long I64Load16U(in Span<byte> m, int a, uint o) => BinaryPrimitives.ReadUInt16LittleEndian(At(m, a, o, 2));
    [MethodImpl(Inline)] public static long I64Load32S(in Span<byte> m, int a, uint o) => BinaryPrimitives.ReadInt32LittleEndian(At(m, a, o, 4));
    [MethodImpl(Inline)] public static long I64Load32U(in Span<byte> m, int a, uint o) => BinaryPrimitives.ReadUInt32LittleEndian(At(m, a, o, 4));

    [MethodImpl(Inline)] public static void I32Store(in Span<byte> m, int a, uint o, int v) => BinaryPrimitives.WriteInt32LittleEndian(At(m, a, o, 4), v);
    [MethodImpl(Inline)] public static void I64Store(in Span<byte> m, int a, uint o, long v) => BinaryPrimitives.WriteInt64LittleEndian(At(m, a, o, 8), v);
    [MethodImpl(Inline)] public static void F32Store(in Span<byte> m, int a, uint o, float v) => BinaryPrimitives.WriteSingleLittleEndian(At(m, a, o, 4), v);
    [MethodImpl(Inline)] public static void F64Store(in Span<byte> m, int a, uint o, double v) => BinaryPrimitives.WriteDoubleLittleEndian(At(m, a, o, 8), v);
    [MethodImpl(Inline)] public static void I32Store8(in Span<byte> m, int a, uint o, int v) => m[Index(m, a, o)] = (byte)v;
    [MethodImpl(Inline)] public static void I32Store16(in Span<byte> m, int a, uint o, int v) => BinaryPrimitives.WriteInt16LittleEndian(At(m, a, o, 2), (short)v);
    [MethodImpl(Inline)] public static void I64Store8(in Span<byte> m, int a, uint o, long v) => m[Index(m, a, o)] = (byte)v;
    [MethodImpl(Inline)] public static void I64Store16(in Span<byte> m, int a, uint o, long v) => BinaryPrimitives.WriteInt16LittleEndian(At(m, a, o, 2), (short)v);
    [MethodImpl(Inline)] public static void I64Store32(in Span<byte> m, int a, uint o, long v) => BinaryPrimitives.WriteInt32LittleEndian(At(m, a, o, 4), (int)v);

    [MethodImpl(Inline)] public static int I32Clz(int a) => BitOperations.LeadingZeroCount((uint)a);
    [MethodImpl(Inline)] public static int I32Ctz(int a) => BitOperations.TrailingZeroCount((uint)a | 0x1_0000_0000UL);
    [MethodImpl(Inline)] public static int I32Popcnt(int a) => BitOperations.PopCount((uint)a);
    [MethodImpl(Inline)] public static long I64Clz(long a) => BitOperations.LeadingZeroCount((ulong)a);
    [MethodImpl(Inline)] public static long I64Ctz(long a) => a == 0 ? 64 : BitOperations.TrailingZeroCount((ulong)a);
    [MethodImpl(Inline)] public static long I64Popcnt(long a) => BitOperations.PopCount((ulong)a);
    [MethodImpl(Inline)] public static int I32Rotl(int a, int b) => (int)BitOperations.RotateLeft((uint)a, b + Opaque);
    [MethodImpl(Inline)] public static int I32Rotr(int a, int b) => (int)BitOperations.RotateRight((uint)a, b + Opaque);
    [MethodImpl(Inline)] public static long I64Rotl(long a, long b) => (long)BitOperations.RotateLeft((ulong)a, (int)b + Opaque);
    [MethodImpl(Inline)] public static long I64Rotr(long a, long b) => (long)BitOperations.RotateRight((ulong)a, (int)b + Opaque);

    [MethodImpl(Inline)] public static int I32DivS(int a, int b) => Numerics.DivideSigned(a, b);
    [MethodImpl(Inline)] public static int I32DivU(int a, int b) => (int)((uint)a / Numerics.Divisor((uint)b));
    [MethodImpl(Inline)] public static int I32RemS(int a, int b) => Numerics.RemainderSigned(a, b);
    [MethodImpl(Inline)] public static int I32RemU(int a, int b) => (int)((uint)a % Numerics.Divisor((uint)b));
    [MethodImpl(Inline)] public static long I64DivS(long a, long b) => Numerics.DivideSigned(a, b);
    [MethodImpl(Inline)] public static long I64DivU(long a, long b) => (long)((ulong)a / Numerics.Divisor((ulong)b));
    [MethodImpl(Inline)] public static long I64RemS(long a, long b) => Numerics.RemainderSigned(a, b);
    [MethodImpl(Inline)] public static long I64RemU(long a, long b) => (long)((ulong)a % Numerics.Divisor((ulong)b));

    [MethodImpl(Inline)] public static int I32Extend8S(int a) => (sbyte)a;
    [MethodImpl(Inline)] public static int I32Extend16S(int a) => (short)a;
    [MethodImpl(Inline)] public static long I64Extend8S(long a) => (sbyte)a;
    [MethodImpl(Inline)] public static long I64Extend16S(long a) => (short)a;
    [MethodImpl(Inline)] public static long I64Extend32S(long a) => (int)a;

    // abs, neg and copysign move bits, so a NaN keeps its payload.
    [MethodImpl(Inline)] public static float F32Abs(float a) => BitConverter.Int32BitsToSingle(BitConverter.SingleToInt32Bits(a) & 0x7FFF_FFFF);
    [MethodImpl(Inline)] public static float F32Neg(float a) => BitConverter.Int32BitsToSingle(BitConverter.SingleToInt32Bits(a) ^ int.MinValue);
    [MethodImpl(Inline)] public static float F32Copysign(float a, float b) => BitConverter.Int32BitsToSingle(
        (BitConverter.SingleToInt32Bits(a) & 0x7FFF_FFFF) | (BitConverter.SingleToInt32Bits(b) & int.MinValue));
    [MethodImpl(Inline)] public static double F64Abs(double a) => BitConverter.Int64BitsToDouble(BitConverter.DoubleToInt64Bits(a) & long.MaxValue);
    [MethodImpl(Inline)] public static double F64Neg(double a) => BitConverter.Int64BitsToDouble(BitConverter.DoubleToInt64Bits(a) ^ long.MinValue);
    [MethodImpl(Inline)] public static double F64Copysign(double a, double b) => BitConverter.Int64BitsToDouble(
        (BitConverter.DoubleToInt64Bits(a) & long.MaxValue) | (BitConverter.DoubleToInt64Bits(b) & long.MinValue));

    [MethodImpl(Inline)] public static float F32Ceil(float a) => C(MathF.Ceiling(a));
    [MethodImpl(Inline)] public static float F32Floor(float a) => C(MathF.Floor(a));
    [MethodImpl(Inline)] public static float F32Trunc(float a) => C(MathF.Truncate(a));
    [MethodImpl(Inline)] public static float F32Nearest(float a) => C(MathF.Round(a, MidpointRounding.ToEven));
    [MethodImpl(Inline)] public static float F32Sqrt(float a) => C(MathF.Sqrt(a));
    [MethodImpl(Inline)] public static float F32Add(float a, float b) => C(a + b);
    [MethodImpl(Inline)] public static float F32Sub(float a, float b) => C(a - b);
    [MethodImpl(Inline)] public static float F32Mul(float a, float b) => C(a * b);
    [MethodImpl(Inline)] public static float F32Div(float a, float b) => C(a / b);
    [MethodImpl(Inline)] public static float F32Min(float a, float b) => C(MathF.Min(a, b));
    [MethodImpl(Inline)] public static float F32Max(float a, float b) => C(MathF.Max(a, b));
    [MethodImpl(Inline)] public static double F64Ceil(double a) => C(Math.Ceiling(a));
    [MethodImpl(Inline)] public static double F64Floor(double a) => C(Math.Floor(a));
    [MethodImpl(Inline)] public static double F64Trunc(double a) => C(Math.Truncate(a));
    [MethodImpl(Inline)] public static double F64Nearest(double a) => C(Math.Round(a, MidpointRounding.ToEven));
    [MethodImpl(Inline)] public static double F64Sqrt(double a) => C(Math.Sqrt(a));
    [MethodImpl(Inline)] public static double F64Add(double a, double b) => C(a + b);
    [MethodImpl(Inline)] public static double F64Sub(double a, double b) => C(a - b);
    [MethodImpl(Inline)] public static double F64Mul(double a, double b) => C(a * b);
    [MethodImpl(Inline)] public static double F64Div(double a, double b) => C(a / b);
    [MethodImpl(Inline)] public static double F64Min(double a, double b) => C(Math.Min(a, b));
    [MethodImpl(Inline)] public static double F64Max(double a, double b) => C(Math.Max(a, b));

    [MethodImpl(Inline)] public static int I32TruncF32S(float a) => Numerics.ToInt32(a);
    [MethodImpl(Inline)] public static int I32TruncF32U(float a) => (int)Numerics.ToUInt32(a);
    [MethodImpl(Inline)] public static int I32TruncF64S(double a) => Numerics.ToInt32(a);
    [MethodImpl(Inline)] public static int I32TruncF64U(double a) => (int)Numerics.ToUInt32(a);
    [MethodImpl(Inline)] public static long I64TruncF32S(float a) => Numerics.ToInt64(a);
    [MethodImpl(Inline)] public static long I64TruncF32U(float a) => (long)Numerics.ToUInt64(a);
    [MethodImpl(Inline)] public static long I64TruncF64S(double a) => Numerics.ToInt64(a);
    [MethodImpl(Inline)] public static long I64TruncF64U(double a) => (long)Numerics.ToUInt64(a);
    [MethodImpl(Inline)] public static int I32TruncSatF32S(float a) => (int)a;
    [MethodImpl(Inline)] public static int I32TruncSatF32U(float a) => (int)(uint)a;
    [MethodImpl(Inline)] public static int I32TruncSatF64S(double a) => (int)a;
    [MethodImpl(Inline)] public static int I32TruncSatF64U(double a) => (int)(uint)a;
    [MethodImpl(Inline)] public static long I64TruncSatF32S(float a) => (long)a;
    [MethodImpl(Inline)] public static long I64TruncSatF32U(float a) => (long)(ulong)a;
    [MethodImpl(Inline)] public static long I64TruncSatF64S(double a) => (long)a;
    [MethodImpl(Inline)] public static long I64TruncSatF64U(double a) => (long)(ulong)a;

    [MethodImpl(Inline)] public static float F32ConvertI32S(int a) => a;
    [MethodImpl(Inline)] public static float F32ConvertI32U(int a) => (uint)a;
    [MethodImpl(Inline)] public static float F32ConvertI64S(long a) => a;
    [MethodImpl(Inline)] public static float F32ConvertI64U(long a) => (ulong)a;
    [MethodImpl(Inline)] public static float F32DemoteF64(double a) => C((float)a);
    [MethodImpl(Inline)] public static double F64ConvertI32S(int a) => a;
    [MethodImpl(Inline)] public static double F64ConvertI32U(int a) => (uint)a;
    [MethodImpl(Inline)] public static double F64ConvertI64S(long a) => a;
    [MethodImpl(Inline)] public static double F64ConvertI64U(long a) => (ulong)a;
    [MethodImpl(Inline)] public static double F64PromoteF32(float a) => C((double)a);
    [MethodImpl(Inline)] public static int I32ReinterpretF32(float a) => BitConverter.SingleToInt32Bits(a);
    [MethodImpl(Inline)] public static long I64ReinterpretF64(double a) => BitConverter.DoubleToInt64Bits(a);
    [MethodImpl(Inline)] public static float F32ReinterpretI32(int a) => BitConverter.Int32BitsToSingle(a + Opaque);
    [MethodImpl(Inline)] public static double F64ReinterpretI64(long a) => BitConverter.Int64BitsToDouble(a + Opaque);
}

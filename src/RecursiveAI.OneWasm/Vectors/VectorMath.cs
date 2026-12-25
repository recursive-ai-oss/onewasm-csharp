using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using V = System.Runtime.Intrinsics.Vector128<byte>;

namespace RecursiveAI.OneWasm.Vectors;

/// <summary>
/// The computations of the <see cref="VectorTable"/>, one static method each, so that the interpreter calls them
/// through the table and compiled code calls them directly, where the .NET compiler inlines them. Results follow
/// the deterministic profile: a NaN that arithmetic makes is the positive canonical one, and each relaxed
/// instruction has the first behaviour its definition lists. Only portable <see cref="Vector128"/> operations are
/// used, so every processor gives the same bits.
/// </summary>
internal static class VectorMath
{
    private const MethodImplOptions Inline = MethodImplOptions.AggressiveInlining;

    // Memory. A load's argument is the bytes read, the rest zero.

    [MethodImpl(Inline)] public static V Same(V a) => a;
    [MethodImpl(Inline)] public static V Load8x8S(V a) => Vector128.WidenLower(a.AsSByte()).AsByte();
    [MethodImpl(Inline)] public static V Load8x8U(V a) => Vector128.WidenLower(a).AsByte();
    [MethodImpl(Inline)] public static V Load16x4S(V a) => Vector128.WidenLower(a.AsInt16()).AsByte();
    [MethodImpl(Inline)] public static V Load16x4U(V a) => Vector128.WidenLower(a.AsUInt16()).AsByte();
    [MethodImpl(Inline)] public static V Load32x2S(V a) => Vector128.WidenLower(a.AsInt32()).AsByte();
    [MethodImpl(Inline)] public static V Load32x2U(V a) => Vector128.WidenLower(a.AsUInt32()).AsByte();
    [MethodImpl(Inline)] public static V Load8Splat(V a) => Vector128.Create(a.GetElement(0));
    [MethodImpl(Inline)] public static V Load16Splat(V a) => Vector128.Create(a.AsUInt16().GetElement(0)).AsByte();
    [MethodImpl(Inline)] public static V Load32Splat(V a) => Vector128.Create(a.AsUInt32().GetElement(0)).AsByte();
    [MethodImpl(Inline)] public static V Load64Splat(V a) => Vector128.Create(a.AsUInt64().GetElement(0)).AsByte();

    // Lanes. A scalar is its bits as a stack slot holds them. Float lanes move as their bits, so a NaN keeps them.

    // Shuffle gives 0 for an index past the last lane, as swizzle must.
    [MethodImpl(Inline)] public static V Swizzle(V a, V b) => Vector128.Shuffle(a, b);
    [MethodImpl(Inline)] public static V Splat8(ulong x) => Vector128.Create((byte)x);
    [MethodImpl(Inline)] public static V Splat16(ulong x) => Vector128.Create((ushort)x).AsByte();
    [MethodImpl(Inline)] public static V Splat32(ulong x) => Vector128.Create((uint)x).AsByte();
    [MethodImpl(Inline)] public static V Splat64(ulong x) => Vector128.Create(x).AsByte();

    [MethodImpl(Inline)] public static ulong Extract8S(V a, int lane) => (uint)a.AsSByte().GetElement(lane);
    [MethodImpl(Inline)] public static ulong Extract8U(V a, int lane) => a.GetElement(lane);
    [MethodImpl(Inline)] public static ulong Extract16S(V a, int lane) => (uint)a.AsInt16().GetElement(lane);
    [MethodImpl(Inline)] public static ulong Extract16U(V a, int lane) => a.AsUInt16().GetElement(lane);
    [MethodImpl(Inline)] public static ulong Extract32(V a, int lane) => a.AsUInt32().GetElement(lane);
    [MethodImpl(Inline)] public static ulong Extract64(V a, int lane) => a.AsUInt64().GetElement(lane);
    [MethodImpl(Inline)] public static V Replace8(V a, int lane, ulong x) => a.WithElement(lane, (byte)x);
    [MethodImpl(Inline)] public static V Replace16(V a, int lane, ulong x) => a.AsUInt16().WithElement(lane, (ushort)x).AsByte();
    [MethodImpl(Inline)] public static V Replace32(V a, int lane, ulong x) => a.AsUInt32().WithElement(lane, (uint)x).AsByte();
    [MethodImpl(Inline)] public static V Replace64(V a, int lane, ulong x) => a.AsUInt64().WithElement(lane, x).AsByte();

    // Comparisons.

    [MethodImpl(Inline)] public static V Equal<T>(V a, V b) => Vector128.Equals(a.As<byte, T>(), b.As<byte, T>()).As<T, byte>();
    [MethodImpl(Inline)] public static V NotEqual<T>(V a, V b) => ~Vector128.Equals(a.As<byte, T>(), b.As<byte, T>()).As<T, byte>();
    [MethodImpl(Inline)] public static V Less<T>(V a, V b) => Vector128.LessThan(a.As<byte, T>(), b.As<byte, T>()).As<T, byte>();
    [MethodImpl(Inline)] public static V Greater<T>(V a, V b) => Vector128.GreaterThan(a.As<byte, T>(), b.As<byte, T>()).As<T, byte>();
    [MethodImpl(Inline)] public static V LessOrEqual<T>(V a, V b) => Vector128.LessThanOrEqual(a.As<byte, T>(), b.As<byte, T>()).As<T, byte>();
    [MethodImpl(Inline)] public static V GreaterOrEqual<T>(V a, V b) => Vector128.GreaterThanOrEqual(a.As<byte, T>(), b.As<byte, T>()).As<T, byte>();

    // Bits.

    [MethodImpl(Inline)] public static V Not(V a) => ~a;
    [MethodImpl(Inline)] public static V And(V a, V b) => a & b;
    [MethodImpl(Inline)] public static V AndNot(V a, V b) => Vector128.AndNot(a, b);
    [MethodImpl(Inline)] public static V Or(V a, V b) => a | b;
    [MethodImpl(Inline)] public static V Xor(V a, V b) => a ^ b;
    [MethodImpl(Inline)] public static V BitSelect(V a, V b, V mask) => Vector128.ConditionalSelect(mask, a, b);
    [MethodImpl(Inline)] public static int AnyTrue(V a) => a == V.Zero ? 0 : 1;

    // Integers. Arithmetic wraps, and a shift count is taken modulo the lane width.

    // Not Vector128.Abs, which may refuse the smallest number; here it stays itself.
    [MethodImpl(Inline)]
    public static V Abs<T>(V a)
        where T : INumberBase<T>
    {
        Vector128<T> x = a.As<byte, T>();
        return Vector128.ConditionalSelect(Vector128.LessThan(x, Vector128<T>.Zero), -x, x).As<T, byte>();
    }

    [MethodImpl(Inline)] public static V Negate<T>(V a) => (-a.As<byte, T>()).As<T, byte>();
    [MethodImpl(Inline)] public static int AllTrue<T>(V a) => Vector128.EqualsAny(a.As<byte, T>(), Vector128<T>.Zero) ? 0 : 1;
    [MethodImpl(Inline)] public static int Bitmask<T>(V a) => (int)a.As<byte, T>().ExtractMostSignificantBits();
    [MethodImpl(Inline)] public static V Add<T>(V a, V b) => (a.As<byte, T>() + b.As<byte, T>()).As<T, byte>();
    [MethodImpl(Inline)] public static V Subtract<T>(V a, V b) => (a.As<byte, T>() - b.As<byte, T>()).As<T, byte>();
    [MethodImpl(Inline)] public static V Multiply<T>(V a, V b) => (a.As<byte, T>() * b.As<byte, T>()).As<T, byte>();

    [MethodImpl(Inline)]
    public static V PopCount(V a)
    {
        a -= (a >>> 1) & Vector128.Create((byte)0x55);
        a = (a & Vector128.Create((byte)0x33)) + ((a >>> 2) & Vector128.Create((byte)0x33));
        return (a + (a >>> 4)) & Vector128.Create((byte)0x0F);
    }

    [MethodImpl(Inline)] public static V ShiftLeft8(V a, int n) => a << (n & 7);
    [MethodImpl(Inline)] public static V ShiftRight8S(V a, int n) => (a.AsSByte() >> (n & 7)).AsByte();
    [MethodImpl(Inline)] public static V ShiftRight8U(V a, int n) => a >>> (n & 7);
    [MethodImpl(Inline)] public static V ShiftLeft16(V a, int n) => (a.AsInt16() << (n & 15)).AsByte();
    [MethodImpl(Inline)] public static V ShiftRight16S(V a, int n) => (a.AsInt16() >> (n & 15)).AsByte();
    [MethodImpl(Inline)] public static V ShiftRight16U(V a, int n) => (a.AsInt16() >>> (n & 15)).AsByte();
    [MethodImpl(Inline)] public static V ShiftLeft32(V a, int n) => (a.AsInt32() << (n & 31)).AsByte();
    [MethodImpl(Inline)] public static V ShiftRight32S(V a, int n) => (a.AsInt32() >> (n & 31)).AsByte();
    [MethodImpl(Inline)] public static V ShiftRight32U(V a, int n) => (a.AsInt32() >>> (n & 31)).AsByte();
    [MethodImpl(Inline)] public static V ShiftLeft64(V a, int n) => (a.AsInt64() << (n & 63)).AsByte();
    [MethodImpl(Inline)] public static V ShiftRight64S(V a, int n) => (a.AsInt64() >> (n & 63)).AsByte();
    [MethodImpl(Inline)] public static V ShiftRight64U(V a, int n) => (a.AsInt64() >>> (n & 63)).AsByte();

    [MethodImpl(Inline)] public static V AddSaturate<T>(V a, V b) => Vector128.AddSaturate(a.As<byte, T>(), b.As<byte, T>()).As<T, byte>();
    [MethodImpl(Inline)] public static V SubtractSaturate<T>(V a, V b) => Vector128.SubtractSaturate(a.As<byte, T>(), b.As<byte, T>()).As<T, byte>();
    [MethodImpl(Inline)] public static V Minimum<T>(V a, V b) => Vector128.Min(a.As<byte, T>(), b.As<byte, T>()).As<T, byte>();
    [MethodImpl(Inline)] public static V Maximum<T>(V a, V b) => Vector128.Max(a.As<byte, T>(), b.As<byte, T>()).As<T, byte>();

    // The average rounded up, without the carry that a sum would lose.
    [MethodImpl(Inline)] public static V Average8(V a, V b) => (a | b) - ((a ^ b) >>> 1);

    [MethodImpl(Inline)]
    public static V Average16(V a, V b) =>
        ((a.AsUInt16() | b.AsUInt16()) - ((a.AsUInt16() ^ b.AsUInt16()) >>> 1)).AsByte();

    // Narrowing reads both as signed and clamps to the narrow type's range.
    [MethodImpl(Inline)] public static V Narrow16S(V a, V b) => Narrow(a.AsInt16(), b.AsInt16(), sbyte.MinValue, sbyte.MaxValue);
    [MethodImpl(Inline)] public static V Narrow16U(V a, V b) => Narrow(a.AsInt16(), b.AsInt16(), byte.MinValue, byte.MaxValue);
    [MethodImpl(Inline)] public static V Narrow32S(V a, V b) => Narrow(a.AsInt32(), b.AsInt32(), short.MinValue, short.MaxValue);
    [MethodImpl(Inline)] public static V Narrow32U(V a, V b) => Narrow(a.AsInt32(), b.AsInt32(), ushort.MinValue, ushort.MaxValue);

    [MethodImpl(Inline)] public static V ExtendLow8S(V a) => Vector128.WidenLower(a.AsSByte()).AsByte();
    [MethodImpl(Inline)] public static V ExtendHigh8S(V a) => Vector128.WidenUpper(a.AsSByte()).AsByte();
    [MethodImpl(Inline)] public static V ExtendLow8U(V a) => Vector128.WidenLower(a).AsByte();
    [MethodImpl(Inline)] public static V ExtendHigh8U(V a) => Vector128.WidenUpper(a).AsByte();
    [MethodImpl(Inline)] public static V ExtendLow16S(V a) => Vector128.WidenLower(a.AsInt16()).AsByte();
    [MethodImpl(Inline)] public static V ExtendHigh16S(V a) => Vector128.WidenUpper(a.AsInt16()).AsByte();
    [MethodImpl(Inline)] public static V ExtendLow16U(V a) => Vector128.WidenLower(a.AsUInt16()).AsByte();
    [MethodImpl(Inline)] public static V ExtendHigh16U(V a) => Vector128.WidenUpper(a.AsUInt16()).AsByte();
    [MethodImpl(Inline)] public static V ExtendLow32S(V a) => Vector128.WidenLower(a.AsInt32()).AsByte();
    [MethodImpl(Inline)] public static V ExtendHigh32S(V a) => Vector128.WidenUpper(a.AsInt32()).AsByte();
    [MethodImpl(Inline)] public static V ExtendLow32U(V a) => Vector128.WidenLower(a.AsUInt32()).AsByte();
    [MethodImpl(Inline)] public static V ExtendHigh32U(V a) => Vector128.WidenUpper(a.AsUInt32()).AsByte();

    // The products of extended lanes cannot overflow, so multiplying in the wide type is exact.
    [MethodImpl(Inline)] public static V MultiplyLow8S(V a, V b) => (Vector128.WidenLower(a.AsSByte()) * Vector128.WidenLower(b.AsSByte())).AsByte();
    [MethodImpl(Inline)] public static V MultiplyHigh8S(V a, V b) => (Vector128.WidenUpper(a.AsSByte()) * Vector128.WidenUpper(b.AsSByte())).AsByte();
    [MethodImpl(Inline)] public static V MultiplyLow8U(V a, V b) => (Vector128.WidenLower(a) * Vector128.WidenLower(b)).AsByte();
    [MethodImpl(Inline)] public static V MultiplyHigh8U(V a, V b) => (Vector128.WidenUpper(a) * Vector128.WidenUpper(b)).AsByte();
    [MethodImpl(Inline)] public static V MultiplyLow16S(V a, V b) => (Vector128.WidenLower(a.AsInt16()) * Vector128.WidenLower(b.AsInt16())).AsByte();
    [MethodImpl(Inline)] public static V MultiplyHigh16S(V a, V b) => (Vector128.WidenUpper(a.AsInt16()) * Vector128.WidenUpper(b.AsInt16())).AsByte();
    [MethodImpl(Inline)] public static V MultiplyLow16U(V a, V b) => (Vector128.WidenLower(a.AsUInt16()) * Vector128.WidenLower(b.AsUInt16())).AsByte();
    [MethodImpl(Inline)] public static V MultiplyHigh16U(V a, V b) => (Vector128.WidenUpper(a.AsUInt16()) * Vector128.WidenUpper(b.AsUInt16())).AsByte();
    [MethodImpl(Inline)] public static V MultiplyLow32S(V a, V b) => (Vector128.WidenLower(a.AsInt32()) * Vector128.WidenLower(b.AsInt32())).AsByte();
    [MethodImpl(Inline)] public static V MultiplyHigh32S(V a, V b) => (Vector128.WidenUpper(a.AsInt32()) * Vector128.WidenUpper(b.AsInt32())).AsByte();
    [MethodImpl(Inline)] public static V MultiplyLow32U(V a, V b) => (Vector128.WidenLower(a.AsUInt32()) * Vector128.WidenLower(b.AsUInt32())).AsByte();
    [MethodImpl(Inline)] public static V MultiplyHigh32U(V a, V b) => (Vector128.WidenUpper(a.AsUInt32()) * Vector128.WidenUpper(b.AsUInt32())).AsByte();

    // Adjacent lanes, taken apart by shifting within the lane twice as wide.
    [MethodImpl(Inline)] public static V AddPairwise8S(V a) => (Low(a.AsInt16()) + (a.AsInt16() >> 8)).AsByte();

    [MethodImpl(Inline)]
    public static V AddPairwise8U(V a) => ((a.AsUInt16() & Vector128.Create((ushort)0xFF)) + (a.AsUInt16() >>> 8)).AsByte();

    [MethodImpl(Inline)] public static V AddPairwise16S(V a) => (Low(a.AsInt32()) + (a.AsInt32() >> 16)).AsByte();

    [MethodImpl(Inline)]
    public static V AddPairwise16U(V a) => ((a.AsUInt32() & Vector128.Create(0xFFFFu)) + (a.AsUInt32() >>> 16)).AsByte();

    [MethodImpl(Inline)]
    public static V Dot16(V a, V b) =>
        ((Low(a.AsInt32()) * Low(b.AsInt32())) + ((a.AsInt32() >> 16) * (b.AsInt32() >> 16))).AsByte();

    // (a * b + 0x4000) >> 15, saturated: only the square of the smallest number is out of range.
    [MethodImpl(Inline)]
    public static V Q15(V a, V b)
    {
        Vector128<int> half = Vector128.Create(0x4000);
        Vector128<int> low = ((Vector128.WidenLower(a.AsInt16()) * Vector128.WidenLower(b.AsInt16())) + half) >> 15;
        Vector128<int> high = ((Vector128.WidenUpper(a.AsInt16()) * Vector128.WidenUpper(b.AsInt16())) + half) >> 15;
        return Narrow(low, high, short.MinValue, short.MaxValue);
    }

    // Floats. abs, neg, pmin and pmax move bits and keep a NaN's; the rest make the canonical NaN.

    [MethodImpl(Inline)]
    public static V FloatAbs<T>(V a)
        where T : IBinaryFloatingPointIeee754<T> => Vector128.AndNot(a.As<byte, T>(), Vector128.Create(T.NegativeZero)).As<T, byte>();

    [MethodImpl(Inline)]
    public static V FloatNegate<T>(V a)
        where T : IBinaryFloatingPointIeee754<T> => (a.As<byte, T>() ^ Vector128.Create(T.NegativeZero)).As<T, byte>();

    [MethodImpl(Inline)] public static V SqrtSingle(V a) => Canonical(Vector128.Sqrt(a.AsSingle()));
    [MethodImpl(Inline)] public static V SqrtDouble(V a) => Canonical(Vector128.Sqrt(a.AsDouble()));
    [MethodImpl(Inline)] public static V FloatAdd<T>(V a, V b) => Canonical(a.As<byte, T>() + b.As<byte, T>());
    [MethodImpl(Inline)] public static V FloatSubtract<T>(V a, V b) => Canonical(a.As<byte, T>() - b.As<byte, T>());
    [MethodImpl(Inline)] public static V FloatMultiply<T>(V a, V b) => Canonical(a.As<byte, T>() * b.As<byte, T>());
    [MethodImpl(Inline)] public static V FloatDivide<T>(V a, V b) => Canonical(a.As<byte, T>() / b.As<byte, T>());

    // Minimum and maximum pass a NaN on and order -0 below 0.
    [MethodImpl(Inline)] public static V FloatMinimum<T>(V a, V b) => Canonical(Vector128.Min(a.As<byte, T>(), b.As<byte, T>()));
    [MethodImpl(Inline)] public static V FloatMaximum<T>(V a, V b) => Canonical(Vector128.Max(a.As<byte, T>(), b.As<byte, T>()));

    [MethodImpl(Inline)]
    public static V PseudoMinimum<T>(V a, V b) =>
        Vector128.ConditionalSelect(Vector128.LessThan(b.As<byte, T>(), a.As<byte, T>()), b.As<byte, T>(), a.As<byte, T>())
            .As<T, byte>();

    [MethodImpl(Inline)]
    public static V PseudoMaximum<T>(V a, V b) =>
        Vector128.ConditionalSelect(Vector128.LessThan(a.As<byte, T>(), b.As<byte, T>()), b.As<byte, T>(), a.As<byte, T>())
            .As<T, byte>();

    [MethodImpl(Inline)] public static V CeilingSingle(V a) => Canonical(Vector128.Ceiling(a.AsSingle()));
    [MethodImpl(Inline)] public static V FloorSingle(V a) => Canonical(Vector128.Floor(a.AsSingle()));
    [MethodImpl(Inline)] public static V TruncateSingle(V a) => Canonical(Vector128.Truncate(a.AsSingle()));
    [MethodImpl(Inline)] public static V NearestSingle(V a) => Canonical(Vector128.Round(a.AsSingle()));
    [MethodImpl(Inline)] public static V CeilingDouble(V a) => Canonical(Vector128.Ceiling(a.AsDouble()));
    [MethodImpl(Inline)] public static V FloorDouble(V a) => Canonical(Vector128.Floor(a.AsDouble()));
    [MethodImpl(Inline)] public static V TruncateDouble(V a) => Canonical(Vector128.Truncate(a.AsDouble()));
    [MethodImpl(Inline)] public static V NearestDouble(V a) => Canonical(Vector128.Round(a.AsDouble()));

    // Conversions. .NET's scalar casts round to nearest, saturate and give 0 for NaN, as these ask.

    [MethodImpl(Inline)]
    public static V Demote(V a)
    {
        Vector128<double> x = a.AsDouble();
        return Canonical(Vector128.Create((float)x.GetElement(0), (float)x.GetElement(1), 0, 0));
    }

    [MethodImpl(Inline)]
    public static V Promote(V a)
    {
        Vector128<float> x = a.AsSingle();
        return Canonical(Vector128.Create((double)x.GetElement(0), x.GetElement(1)));
    }

    [MethodImpl(Inline)] public static V TruncateSigned(V a) => Vector128.ConvertToInt32(a.AsSingle()).AsByte();
    [MethodImpl(Inline)] public static V TruncateUnsigned(V a) => Vector128.ConvertToUInt32(a.AsSingle()).AsByte();

    [MethodImpl(Inline)]
    public static V TruncateSignedZero(V a)
    {
        Vector128<double> x = a.AsDouble();
        return Vector128.Create((int)x.GetElement(0), (int)x.GetElement(1), 0, 0).AsByte();
    }

    [MethodImpl(Inline)]
    public static V TruncateUnsignedZero(V a)
    {
        Vector128<double> x = a.AsDouble();
        return Vector128.Create((uint)x.GetElement(0), (uint)x.GetElement(1), 0, 0).AsByte();
    }

    [MethodImpl(Inline)] public static V ConvertSigned(V a) => Vector128.ConvertToSingle(a.AsInt32()).AsByte();

    [MethodImpl(Inline)]
    public static V ConvertUnsigned(V a)
    {
        Vector128<uint> x = a.AsUInt32();
        return Vector128.Create((float)x.GetElement(0), (float)x.GetElement(1), (float)x.GetElement(2), (float)x.GetElement(3))
            .AsByte();
    }

    [MethodImpl(Inline)]
    public static V ConvertLowSigned(V a)
    {
        Vector128<int> x = a.AsInt32();
        return Vector128.Create((double)x.GetElement(0), x.GetElement(1)).AsByte();
    }

    [MethodImpl(Inline)]
    public static V ConvertLowUnsigned(V a)
    {
        Vector128<uint> x = a.AsUInt32();
        return Vector128.Create((double)x.GetElement(0), x.GetElement(1)).AsByte();
    }

    // Relaxed operations.

    [MethodImpl(Inline)]
    public static V MultiplyAdd<T>(V a, V b, V c) => Canonical((a.As<byte, T>() * b.As<byte, T>()) + c.As<byte, T>());

    [MethodImpl(Inline)]
    public static V NegatedMultiplyAdd<T>(V a, V b, V c)
        where T : IBinaryFloatingPointIeee754<T> =>
        Canonical(((a.As<byte, T>() ^ Vector128.Create(T.NegativeZero)) * b.As<byte, T>()) + c.As<byte, T>());

    [MethodImpl(Inline)]
    public static V RelaxedDot(V a, V b) => Vector128.AddSaturate(
        Low(a.AsInt16()) * Low(b.AsInt16()), (a.AsInt16() >> 8) * (b.AsInt16() >> 8)).AsByte();

    [MethodImpl(Inline)]
    public static V RelaxedDotAdd(V a, V b, V c)
    {
        Vector128<int> pairs = RelaxedDot(a, b).AsInt32();
        return (Low(pairs) + (pairs >> 16) + c.AsInt32()).AsByte();
    }

    // Every NaN lane becomes the positive canonical one. (.NET's own NaN constant has the sign bit set.)
    [MethodImpl(Inline)]
    private static V Canonical<T>(Vector128<T> value)
    {
        V nan = typeof(T) == typeof(float)
            ? Vector128.Create(0x7FC0_0000u).AsByte()
            : Vector128.Create(0x7FF8_0000_0000_0000UL).AsByte();
        return Vector128.ConditionalSelect(Vector128.Equals(value, value).As<T, byte>(), value.As<T, byte>(), nan);
    }

    // The low half of each lane, sign-extended.
    [MethodImpl(Inline)]
    private static Vector128<short> Low(Vector128<short> value) => (value << 8) >> 8;

    [MethodImpl(Inline)]
    private static Vector128<int> Low(Vector128<int> value) => (value << 16) >> 16;

    [MethodImpl(Inline)]
    private static V Narrow(Vector128<short> low, Vector128<short> high, int minimum, int maximum)
    {
        Vector128<short> min = Vector128.Create((short)minimum);
        Vector128<short> max = Vector128.Create((short)maximum);
        return Vector128.Narrow(Vector128.Min(Vector128.Max(low, min), max), Vector128.Min(Vector128.Max(high, min), max))
            .AsByte();
    }

    [MethodImpl(Inline)]
    private static V Narrow(Vector128<int> low, Vector128<int> high, int minimum, int maximum)
    {
        Vector128<int> min = Vector128.Create(minimum);
        Vector128<int> max = Vector128.Create(maximum);
        return Vector128.Narrow(Vector128.Min(Vector128.Max(low, min), max), Vector128.Min(Vector128.Max(high, min), max))
            .AsByte();
    }
}

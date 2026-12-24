using System.Runtime.CompilerServices;

namespace RecursiveAI.OneWasm.Runtime;

/// <summary>
/// The numeric rules that .NET's operators do not already give (specification section "Numerics"). Every
/// float result that is a NaN is the positive canonical one, as the deterministic profile requires; only
/// <c>neg</c>, <c>abs</c>, <c>copysign</c> and the instructions that move bits keep a NaN's bits.
/// </summary>
internal static class Numerics
{
    public const ulong CanonicalNaN32 = 0x7FC0_0000;

    public const ulong CanonicalNaN64 = 0x7FF8_0000_0000_0000;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float Single(ulong slot) => BitConverter.UInt32BitsToSingle((uint)slot);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double Double(ulong slot) => BitConverter.UInt64BitsToDouble(slot);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong Bits(float value) =>
        float.IsNaN(value) ? CanonicalNaN32 : BitConverter.SingleToUInt32Bits(value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong Bits(double value) =>
        double.IsNaN(value) ? CanonicalNaN64 : BitConverter.DoubleToUInt64Bits(value);

    public static int DivideSigned(int left, int right)
    {
        if (right == 0)
        {
            Traps.Throw(WasmTrapKind.IntegerDivideByZero);
        }

        if (right == -1 && left == int.MinValue)
        {
            Traps.Throw(WasmTrapKind.IntegerOverflow);
        }

        return left / right;
    }

    public static long DivideSigned(long left, long right)
    {
        if (right == 0)
        {
            Traps.Throw(WasmTrapKind.IntegerDivideByZero);
        }

        if (right == -1 && left == long.MinValue)
        {
            Traps.Throw(WasmTrapKind.IntegerOverflow);
        }

        return left / right;
    }

    // .NET throws for the smallest number's remainder by -1; WebAssembly gives 0.
    public static int RemainderSigned(int left, int right)
    {
        if (right == 0)
        {
            Traps.Throw(WasmTrapKind.IntegerDivideByZero);
        }

        return right == -1 ? 0 : left % right;
    }

    public static long RemainderSigned(long left, long right)
    {
        if (right == 0)
        {
            Traps.Throw(WasmTrapKind.IntegerDivideByZero);
        }

        return right == -1 ? 0 : left % right;
    }

    public static uint Divisor(uint value)
    {
        if (value == 0)
        {
            Traps.Throw(WasmTrapKind.IntegerDivideByZero);
        }

        return value;
    }

    public static ulong Divisor(ulong value)
    {
        if (value == 0)
        {
            Traps.Throw(WasmTrapKind.IntegerDivideByZero);
        }

        return value;
    }

    // Trapping conversions. A float operand is widened, which changes no value, so one check serves both.
    public static int ToInt32(double value)
    {
        double whole = Whole(value);
        if (whole < -2147483648.0 || whole > 2147483647.0)
        {
            Traps.Throw(WasmTrapKind.IntegerOverflow);
        }

        return (int)whole;
    }

    public static uint ToUInt32(double value)
    {
        double whole = Whole(value);
        if (whole < 0 || whole > 4294967295.0)
        {
            Traps.Throw(WasmTrapKind.IntegerOverflow);
        }

        return (uint)whole;
    }

    public static long ToInt64(double value)
    {
        double whole = Whole(value);
        if (whole < -9223372036854775808.0 || whole >= 9223372036854775808.0)
        {
            Traps.Throw(WasmTrapKind.IntegerOverflow);
        }

        return (long)whole;
    }

    public static ulong ToUInt64(double value)
    {
        double whole = Whole(value);
        if (whole < 0 || whole >= 18446744073709551616.0)
        {
            Traps.Throw(WasmTrapKind.IntegerOverflow);
        }

        return (ulong)whole;
    }

    private static double Whole(double value)
    {
        if (double.IsNaN(value))
        {
            Traps.Throw(WasmTrapKind.InvalidConversionToInteger);
        }

        return Math.Truncate(value);
    }
}

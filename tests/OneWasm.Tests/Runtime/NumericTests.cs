namespace RecursiveAI.OneWasm.Tests.Runtime;

public class NumericTests
{
    private static WasmInstance Binary(string op, string type, string? result = null) => Wat.Load($"""
        (module (func (export "f") (param {type} {type}) (result {result ?? type}) local.get 0 local.get 1 {type}.{op}))
        """);

    private static WasmInstance Unary(string op, string from, string to) => Wat.Load($"""
        (module (func (export "f") (param {from}) (result {to}) local.get 0 {op}))
        """);

    [Fact]
    public void DivisionTrapsAndRemainderOfTheSmallestByMinusOneIsZero()
    {
        WasmInstance div = Binary("div_s", "i32");
        Assert.Equal(-3, div.Call("f", 7, -2).AsInt32());
        Assert.Equal(WasmTrapKind.IntegerOverflow, div.Trap("f", int.MinValue, -1));
        Assert.Equal(WasmTrapKind.IntegerDivideByZero, div.Trap("f", 1, 0));
        Assert.Equal(0, Binary("rem_s", "i32").Call("f", int.MinValue, -1).AsInt32());
        Assert.Equal(0L, Binary("rem_s", "i64").Call("f", long.MinValue, -1L).AsInt64());
        Assert.Equal(WasmTrapKind.IntegerOverflow, Binary("div_s", "i64").Trap("f", long.MinValue, -1L));
        Assert.Equal(int.MaxValue, Binary("div_u", "i32").Call("f", -1, 2).AsInt32());
        Assert.Equal(WasmTrapKind.IntegerDivideByZero, Binary("rem_u", "i64").Trap("f", 1L, 0L));
    }

    [Fact]
    public void ShiftCountsWrapAndConstantsMatchRegisters()
    {
        Assert.Equal(2, Binary("shl", "i32").Call("f", 1, 33).AsInt32());
        Assert.Equal(-1, Binary("shr_s", "i32").Call("f", int.MinValue, 31).AsInt32());
        Assert.Equal(1, Binary("shr_u", "i32").Call("f", int.MinValue, -1).AsInt32());
        Assert.Equal(3, Binary("rotl", "i32").Call("f", unchecked((int)0x8000_0001), 1).AsInt32());
        Assert.Equal(2L, Binary("shl", "i64").Call("f", 1L, 65L).AsInt64());

        WasmInstance immediate = Wat.Load("""
            (module
              (func (export "shl") (param i64) (result i64) local.get 0 i64.const 65 i64.shl)
              (func (export "add") (param i64) (result i64) local.get 0 i64.const -1 i64.add)
              (func (export "big") (param i64) (result i64) local.get 0 i64.const 0x100000000 i64.add)
              (func (export "or") (param i64) (result i64) i64.const -2 local.get 0 i64.or)
              (func (export "sub") (param i32) (result i32) i32.const 10 local.get 0 i32.sub)
              (func (export "lt") (param i32) (result i32) i32.const 10 local.get 0 i32.lt_s))
            """);
        Assert.Equal(2L, immediate.Call("shl", 1L).AsInt64());
        Assert.Equal(4L, immediate.Call("add", 5L).AsInt64());
        Assert.Equal(0x1_0000_0005L, immediate.Call("big", 5L).AsInt64());
        Assert.Equal(-1L, immediate.Call("or", 1L).AsInt64());
        Assert.Equal(7, immediate.Call("sub", 3).AsInt32());
        Assert.Equal(1, immediate.Call("lt", 11).AsInt32());
        Assert.Equal(0, immediate.Call("lt", 9).AsInt32());
    }

    [Fact]
    public void FloatMinMaxAndRoundingKeepTheSignOfZero()
    {
        const ulong NegativeZero = 0x8000_0000_0000_0000;
        Assert.Equal(NegativeZero, Bits(Binary("min", "f64").Call("f", 0.0, -0.0)));
        Assert.Equal(0UL, Bits(Binary("max", "f64").Call("f", -0.0, 0.0)));
        Assert.Equal(0x8000_0000u, Bits32(Binary("min", "f32").Call("f", -0.0f, 0.0f)));
        Assert.Equal(0x7FC0_0000u, Bits32(Binary("max", "f32").Call("f", 1.0f, float.NaN)));

        WasmInstance nearest = Unary("f64.nearest", "f64", "f64");
        Assert.Equal(2.0, nearest.Call("f", 2.5).AsDouble());
        Assert.Equal(4.0, nearest.Call("f", 3.5).AsDouble());
        Assert.Equal(NegativeZero, Bits(nearest.Call("f", -0.5)));
        Assert.Equal(NegativeZero, Bits(Unary("f64.ceil", "f64", "f64").Call("f", -0.5)));
        Assert.Equal(0x8000_0000u, Bits32(Unary("f32.nearest", "f32", "f32").Call("f", -0.5f)));
    }

    [Fact]
    public void ArithmeticGivesTheCanonicalNaNAndSignOperationsKeepBits()
    {
        const ulong Canonical = 0x7FF8_0000_0000_0000;
        double payload = BitConverter.UInt64BitsToDouble(0xFFF0_0000_0000_0123);
        Assert.Equal(Canonical, Bits(Binary("div", "f64").Call("f", 0.0, 0.0)));
        Assert.Equal(Canonical, Bits(Binary("add", "f64").Call("f", payload, 1.0)));
        Assert.Equal(Canonical, Bits(Unary("f64.sqrt", "f64", "f64").Call("f", -1.0)));
        Assert.Equal(0x7FF0_0000_0000_0123UL, Bits(Unary("f64.neg", "f64", "f64").Call("f", payload)));
        float single = BitConverter.UInt32BitsToSingle(0xFF80_0001);
        Assert.Equal(Canonical, Bits(Unary("f64.promote_f32", "f32", "f64").Call("f", single)));
        Assert.Equal(0x7FC0_0000u, Bits32(Unary("f32.demote_f64", "f64", "f32").Call("f", payload)));

        // Passed as integers: the .NET compiler may quiet a signalling NaN it sees as a float constant.
        WasmInstance abs = Wat.Load("""
            (module (func (export "f") (param i32) (result i32)
              local.get 0 f32.reinterpret_i32 f32.abs i32.reinterpret_f32))
            """);
        Assert.Equal(0x7F80_0001, abs.Call("f", unchecked((int)0xFF80_0001)).AsInt32());
    }

    [Theory]
    [InlineData("i32.trunc_f32_s", -2147483648.0, int.MinValue)]
    [InlineData("i32.trunc_f64_s", -2147483648.9, int.MinValue)]
    [InlineData("i32.trunc_f64_s", 2147483647.9, int.MaxValue)]
    [InlineData("i32.trunc_f64_u", -0.9, 0)]
    [InlineData("i32.trunc_f64_u", 4294967295.9, -1)]
    public void TruncationAtTheEdges(string op, double input, int expected)
    {
        string from = op.Contains("f32", StringComparison.Ordinal) ? "f32" : "f64";
        WasmValue value = from == "f32" ? (WasmValue)(float)input : input;
        Assert.Equal(expected, Unary(op, from, "i32").Call("f", value).AsInt32());
    }

    [Theory]
    [InlineData("i32.trunc_f64_s", "i32", 2147483648.0)]
    [InlineData("i32.trunc_f64_s", "i32", -2147483649.0)]
    [InlineData("i32.trunc_f64_u", "i32", -1.0)]
    [InlineData("i64.trunc_f64_s", "i64", 9223372036854775808.0)]
    [InlineData("i64.trunc_f64_u", "i64", 18446744073709551616.0)]
    public void TruncationTrapsOutOfRangeAndOnNaN(string op, string to, double input)
    {
        WasmInstance instance = Unary(op, "f64", to);
        Assert.Equal(WasmTrapKind.IntegerOverflow, instance.Trap("f", input));
        Assert.Equal(WasmTrapKind.InvalidConversionToInteger, instance.Trap("f", double.NaN));
    }

    [Fact]
    public void SaturatingTruncationAndUnsignedConversionRounding()
    {
        Assert.Equal(int.MaxValue, Unary("i32.trunc_sat_f64_s", "f64", "i32").Call("f", 1e10).AsInt32());
        Assert.Equal(0, Unary("i32.trunc_sat_f64_s", "f64", "i32").Call("f", double.NaN).AsInt32());
        Assert.Equal(0L, Unary("i64.trunc_sat_f32_u", "f32", "i64").Call("f", -5.0f).AsInt64());
        Assert.Equal(-1L, Unary("i64.trunc_sat_f64_u", "f64", "i64").Call("f", 1e30).AsInt64());

        // 2^63 + 2^39 + 1 is just above halfway and must round up, not to even.
        long input = unchecked((long)0x8000_0080_0000_0001);
        Assert.Equal(0x5F00_0001u, Bits32(Unary("f32.convert_i64_u", "i64", "f32").Call("f", input)));
        Assert.Equal(4294967295.0, Unary("f64.convert_i32_u", "i32", "f64").Call("f", -1).AsDouble());
        Assert.Equal(-1L, Unary("i64.extend_i32_s", "i32", "i64").Call("f", -1).AsInt64());
        Assert.Equal(0xFFFF_FFFFL, Unary("i64.extend_i32_u", "i32", "i64").Call("f", -1).AsInt64());
        Assert.Equal(64L, Unary("i64.ctz", "i64", "i64").Call("f", 0L).AsInt64());
        Assert.Equal(32, Unary("i32.ctz", "i32", "i32").Call("f", 0).AsInt32());
        Assert.Equal(-128, Unary("i32.extend8_s", "i32", "i32").Call("f", 0x80).AsInt32());
    }

    private static ulong Bits(WasmValue value) => BitConverter.DoubleToUInt64Bits(value.AsDouble());

    private static uint Bits32(WasmValue value) => BitConverter.SingleToUInt32Bits(value.AsSingle());
}

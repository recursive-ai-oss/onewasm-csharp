using System.Runtime.Intrinsics;
using RecursiveAI.OneWasm.Text;

namespace RecursiveAI.OneWasm.Tests.Runtime;

// The instructions themselves are covered by the official scripts; these cover what a v128's two slots touch.
public class VectorTests
{
    private static Vector128<byte> Words(params int[] lanes) => Vector128.Create(lanes).AsByte();

    [Fact]
    public void TwoSlotValuesPassThroughCallsGlobalsSelectAndBranches()
    {
        var store = new WasmStore();
        Vector128<byte> seen = default;
        WasmImports imports = new WasmImports().Add(
            "host",
            "swap",
            store.CreateFunction<int, Vector128<byte>, Vector128<byte>>((_, v) =>
            {
                seen = v;
                return ~v;
            }));
        WasmInstance instance = Wat.Load(
            """
            (module
              (import "host" "swap" (func $swap (param i32 v128) (result v128)))
              (global $g (mut v128) (v128.const i32x4 9 9 9 9))
              (global (export "copy") v128 (v128.const i32x4 1 2 3 4))
              (func $pick (param i32 v128 v128) (result v128 i32)
                (select (local.get 1) (local.get 2) (local.get 0))
                (i32.const 7))
              (func (export "run") (param $c i32) (param $a v128) (param $b v128) (result i32 v128)
                (local $n i32) (local $v v128)
                (call $pick (local.get $c) (local.get $a) (local.get $b))
                (local.set $n)
                (local.set $v)
                (global.set $g (call $swap (i32.const 1) (local.get $v)))
                (local.get $n)
                (block (result v128)
                  (i32.const 5)
                  (global.get $g)
                  (br_table 0 0 (local.get $c))))
              (func (export "ret") (param v128) (result v128) (return (local.get 0))))
            """,
            imports,
            store);
        Vector128<byte> a = Words(1, 2, 3, 4);
        Vector128<byte> b = Words(5, 6, 7, 8);

        WasmValue[] results = instance.GetFunction("run").Invoke(0, WasmValue.FromVector128(a), WasmValue.FromVector128(b));

        Assert.Equal(b, seen);
        Assert.Equal(7, results[0].AsInt32());
        Assert.Equal(~b, results[1].AsVector128());
        Assert.Equal(a, instance.Call("ret", WasmValue.FromVector128(a)).AsVector128());
        Assert.Equal(Words(1, 2, 3, 4), instance.GetGlobal("copy").Value.AsVector128());
    }

    [Theory]
    [InlineData("(drop (i8x16.extract_lane_u 16 (local.get 0)))")]
    [InlineData("(drop (i8x16.shuffle 0 1 2 3 4 5 6 7 8 9 10 11 12 13 14 32 (local.get 0) (local.get 0)))")]
    [InlineData("(v128.store64_lane 2 (i32.const 0) (local.get 0))")]
    [InlineData("(drop (v128.load align=32 (i32.const 0)))")]
    [InlineData("(drop (i32x4.add (local.get 0) (i32.const 0)))")]
    public void InvalidVectorCodeIsRefused(string body)
    {
        byte[] bytes = WasmText.ToBinary($"(module (memory 1) (func (param v128) {body}))");

        Assert.Throws<WasmCompileException>(() => WasmModule.Compile(bytes));
    }

    [Theory]
    // Past the last vector instruction, an unused number, and a truncated constant.
    [InlineData(new byte[] { 0xFD, 0x94, 0x02 })]
    [InlineData(new byte[] { 0xFD, 0x9A, 0x01 })]
    [InlineData(new byte[] { 0xFD, 0xFF, 0xFF, 0xFF, 0xFF, 0x0F })]
    [InlineData(new byte[] { 0xFD, 0x0C, 1, 2, 3 })]
    public void UnknownOrTruncatedVectorCodeIsRefused(byte[] instruction)
    {
        byte[] body = [0, .. instruction, 0x0B];
        byte[] bytes =
        [
            0, 0x61, 0x73, 0x6D, 1, 0, 0, 0, 1, 4, 1, 0x60, 0, 0, 3, 2, 1, 0,
            10, (byte)(body.Length + 2), 1, (byte)body.Length, .. body,
        ];

        Assert.Throws<WasmCompileException>(() => WasmModule.Compile(bytes));
    }

    [Theory]
    [InlineData("v128.load", "", 65521)]
    [InlineData("v128.load32_splat", "", 65533)]
    [InlineData("v128.load16_lane", "(v128.const i64x2 0 0)", 65535)]
    [InlineData("v128.store", "(v128.const i64x2 1 1)", 65521)]
    [InlineData("v128.load", "", -1)]
    public void AccessPastTheEndTrapsAndWritesNothing(string instruction, string operand, int address)
    {
        string access = instruction.EndsWith("lane", StringComparison.Ordinal)
            ? $"(drop ({instruction} 0 (local.get 0) {operand}))"
            : instruction == "v128.store" ? $"({instruction} (local.get 0) {operand})"
            : $"(drop ({instruction} offset=1 (local.get 0)))";
        WasmInstance instance = Wat.Load($"(module (memory (export \"m\") 1) (func (export \"f\") (param i32) {access}))");

        Assert.Equal(WasmTrapKind.MemoryOutOfBounds, instance.Trap("f", address));
        Assert.Equal(-1, instance.GetMemory("m").Buffer.AsSpan().IndexOfAnyExcept((byte)0));
    }

    [Fact]
    public void RelaxedInstructionsAndArithmeticNaNsHaveOneResult()
    {
        WasmInstance instance = Wat.Load(
            """
            (module
              (func (export "nan") (result v128)
                (f32x4.add (v128.const f32x4 -nan:0x1 inf 1 0) (v128.const f32x4 0 -inf 1 -0)))
              (func (export "madd") (result v128)
                (f64x2.relaxed_madd
                  (v128.const f64x2 0x1.0000000000001p0 1)
                  (v128.const f64x2 0x1.0000000000001p0 1)
                  (v128.const f64x2 -0x1.0000000000002p0 1)))
              (func (export "dot") (result v128)
                (i16x8.relaxed_dot_i8x16_i7x16_s
                  (v128.const i8x16 -128 -128 0 0 0 0 0 0 0 0 0 0 0 0 0 0)
                  (v128.const i8x16 -128 -128 0 0 0 0 0 0 0 0 0 0 0 0 0 0)))
              (func (export "trunc") (result v128)
                (i32x4.relaxed_trunc_f32x4_s (v128.const f32x4 nan 3e9 -3e9 -1.9)))
              (func (export "swizzle") (result v128)
                (i8x16.relaxed_swizzle
                  (v128.const i8x16 1 2 3 4 5 6 7 8 9 10 11 12 13 14 15 16)
                  (v128.const i8x16 15 16 -1 0 0 0 0 0 0 0 0 0 0 0 0 0))))
            """);

        Assert.Equal(
            Vector128.Create(0x7FC00000u, 0x7FC00000u, 0x40000000u, 0u).AsByte(), instance.Call("nan").AsVector128());

        // Fused, the first lane would keep the bit the product loses.
        Assert.Equal(Vector128.Create(0.0, 2.0).AsByte(), instance.Call("madd").AsVector128());
        Assert.Equal(Vector128.Create((short)32767, 0, 0, 0, 0, 0, 0, 0).AsByte(), instance.Call("dot").AsVector128());
        Assert.Equal(Words(0, int.MaxValue, int.MinValue, -1), instance.Call("trunc").AsVector128());
        Assert.Equal(
            Vector128.Create((byte)16, 0, 0, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1), instance.Call("swizzle").AsVector128());
    }
}

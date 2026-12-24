using RecursiveAI.OneWasm.Runtime.Compiled;
using RecursiveAI.OneWasm.Text;

namespace RecursiveAI.OneWasm.Tests.Compiled;

public class PauseAnalysisTests
{
    [Fact]
    public void OnlyWhatCanBeACallerAtAPauseMayPause()
    {
        WasmModule module = WasmModule.Compile(WasmText.ToBinary("""
            (module
              (type $t (func))
              (import "m" "pauses" (func $pauses))
              (import "m" "plain" (func $plain))
              (table 1 funcref)
              (func $leaf)
              (func $self (call $self) (call $leaf) (call $plain))
              (func $direct (call $pauses))
              (func $above (call $leaf) (call $up))
              (func $up (call $direct))
              (func $tail (return_call $up))
              (func $indirect (call_indirect (type $t) (i32.const 0)))
              (func $overIndirect (call $self) (call $indirect))
              (func $ping (call $pong))
              (func $pong (call $ping) (call $pauses)))
            """));

        bool[] result = PauseAnalysis.Of(module.Data, [true, false])!;

        Assert.Equal(
            [true, false, false, false, true, true, true, true, true, true, true, true],
            result);
        Assert.Same(result, PauseAnalysis.Of(module.Data, [true, false]));

        // Bound in one way too many, nothing is known and everything may pause.
        Assert.NotNull(PauseAnalysis.Of(module.Data, [false, false]));
        Assert.NotNull(PauseAnalysis.Of(module.Data, [false, true]));
        Assert.NotNull(PauseAnalysis.Of(module.Data, [true, true]));
        WasmModule one = WasmModule.Compile(WasmText.ToBinary("""(module (import "m" "a" (func)) (import "m" "b" (func)) (import "m" "c" (func)) (func))"""));
        for (int i = 0; i < 4; i++)
        {
            Assert.NotNull(PauseAnalysis.Of(one.Data, [(i & 1) != 0, (i & 2) != 0, false]));
        }

        Assert.Null(PauseAnalysis.Of(one.Data, [false, false, true]));
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    public void TooMuchCodeIsNotAnalyzed(int over, bool analyzed)
    {
        // One function of nothing but nops: a count of no locals, the nops and the end.
        int size = PauseAnalysis.MaxCodeBytes + over;
        var code = new byte[size];
        code.AsSpan(1).Fill(0x01);
        code[^1] = 0x0B;
        byte[] module =
        [
            0, 0x61, 0x73, 0x6D, 1, 0, 0, 0, 1, 4, 1, 0x60, 0, 0, 3, 2, 1, 0,
            10, .. Unsigned(size + 1 + Unsigned(size).Length), 1, .. Unsigned(size), .. code,
        ];

        Assert.Equal(analyzed, PauseAnalysis.Of(WasmModule.Compile(module).Data, []) is not null);
    }

    private static byte[] Unsigned(int value)
    {
        var bytes = new List<byte>();
        for (; value >= 0x80; value >>= 7)
        {
            bytes.Add((byte)(value | 0x80));
        }

        bytes.Add((byte)value);
        return [.. bytes];
    }
}

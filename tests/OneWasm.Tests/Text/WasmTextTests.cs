using System.Globalization;
using RecursiveAI.OneWasm.Text;

namespace RecursiveAI.OneWasm.Tests.Text;

public class WasmTextTests
{
    [Fact]
    public void EncodesAModuleToTheExpectedBytes()
    {
        byte[] bytes = WasmText.ToBinary(
            "(module (func (export \"f\") (param $x i32) (result i32) (i32.add (local.get $x) (i32.const -1))))");

        Assert.Equal(
            "0061736D01000000" + "0106" + "0160017F017F" + "03020100" + "07050101660000" + "0A09010700200041 7F6A0B"
                .Replace(" ", "", StringComparison.Ordinal),
            Convert.ToHexString(bytes));
    }

    [Theory]
    // Ties go to the even value, below, at and above the halfway point.
    [InlineData("f32", "0x1.000001p0", "0000803F")]
    [InlineData("f32", "0x1.000003p0", "0200803F")]
    [InlineData("f32", "0x1.0000010000000000001p0", "0100803F")]
    [InlineData("f32", "0x1p-149", "01000000")]
    [InlineData("f32", "0x1p-150", "00000000")]
    [InlineData("f32", "-nan:0x1", "010080FF")]
    [InlineData("f64", "0x1.fffffffffffffp1023", "FFFFFFFFFFFFEF7F")]
    [InlineData("f64", "1_000.5", "0000000000448F40")]
    public void RoundsFloatLiterals(string type, string literal, string littleEndian)
    {
        string hex = Convert.ToHexString(WasmText.ToBinary($"(func (drop ({type}.const {literal})))"));

        Assert.EndsWith(littleEndian + "1A0B", hex, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("(func (drop (f32.const 0x1.ffffffp127)))")]
    [InlineData("(func (drop (i32.const 0x1_0000_0000)))")]
    [InlineData("(func block $a end $b)")]
    [InlineData("(func (i32.add i32.const 1))")]
    [InlineData("(func) (import \"a\" \"b\" (func))")]
    [InlineData("(memory 1")]
    public void RefusesMalformedText(string text) =>
        Assert.Throws<WasmCompileException>(() => WasmText.ToBinary(text));

    [Fact]
    public void ErrorsGiveLineColumnAndOffset()
    {
        WasmCompileException error = Assert.Throws<WasmCompileException>(() => WasmText.ToBinary("(module\n  (bad))"));

        Assert.StartsWith("line 2, column 4:", error.Message, StringComparison.Ordinal);
        Assert.Equal(11, error.Offset);
    }

    [Fact]
    public void DeepNestingStopsAtTheLimitWithoutUsingTheHostStack()
    {
        const int Depth = 1_000_000;
        string folded = "(func " + string.Concat(Enumerable.Repeat("(block ", Depth)) + new string(')', Depth + 1);

        WasmLimitException error = Assert.Throws<WasmLimitException>(() => WasmText.ToBinary(folded));
        Assert.Equal(WasmLimitKind.Nesting, error.Kind);

        // Comments, annotations and parentheses outside code only count.
        string open = new('(', Depth);
        Assert.Throws<WasmCompileException>(() => WasmText.ToBinary(open + new string(')', Depth)));
        Assert.Equal(8, WasmText.ToBinary("(@a " + open + new string(')', Depth) + ")").Length);
    }

    [Fact]
    public void TooLongATextIsRefused()
    {
        WasmLimitException error = Assert.Throws<WasmLimitException>(
            () => WasmText.ToBinary("(module)", new WasmLimits { MaxModuleSize = 4 }));

        Assert.Equal(WasmLimitKind.ModuleSize, error.Kind);
    }

    // Damaged text must give one of the engine's errors and nothing else. ONEWASM_TEXT_FUZZ raises the number
    // of rounds and ONEWASM_TEXT_FUZZ_SEED picks another sequence.
    [Fact]
    public void DamagedTextFailsCleanly()
    {
        string[] seeds =
        [
            "(module $m (type $t (func (param i32) (result i32))) (import \"a\" \"b\" (func $i (type $t)))"
                + "(table 2 funcref) (memory (data \"x\\00\\u{1F600}\")) (global $g (mut i64) (i64.const -0x8000))"
                + "(func $f (export \"f\") (param $p i32) (result i32) (local f32 f64)"
                + "(block $l (result i32) (loop (br_table $l 0 1 (local.get $p))) (i32.const 1))"
                + "if (result i32) i32.const 1 else (call_indirect (type $t) (i32.const 2) (i32.const 0)) end)"
                + "(elem (i32.const 0) $f $i) (start 1) ;; c\n (; (; n ;) ;) (@a x))",
            "(rec (type $s (sub (struct (field $x (mut (ref null $s))) (field i8)))) (type (array i16)))"
                + "(tag $e (param i32)) (func (try_table (catch $e 0) (catch_all_ref 0) (throw $e (i32.const 0))))"
                + "(memory i64 1) (func (v128.store8_lane 0 offset=1 align=1 2 (i64.const 0) (v128.const i16x8 0 1 2 3 4 5 6 7)))"
                + "(func (param (ref $s)) (drop (struct.get $s $x (local.get 0))) (drop (ref.test (ref null any) (ref.null none))))"
                + "(func (drop (f32.const nan:0x200000)) (drop (f64.const -0x1.8p-3)) (memory.init 0 (i32.const 0)))",
        ];
        string[] pieces = ["(", ")", " ", "\"", ";", "$", "@", "0x", "-", "_", ".", "end", "else", "then", "type", "\\", "\uD800", "4294967296", "(;", ";)"];
        int rounds = int.TryParse(Environment.GetEnvironmentVariable("ONEWASM_TEXT_FUZZ"), CultureInfo.InvariantCulture, out int n) ? n : 20_000;
        int seed = int.TryParse(Environment.GetEnvironmentVariable("ONEWASM_TEXT_FUZZ_SEED"), CultureInfo.InvariantCulture, out int s) ? s : 1;
        foreach (string text in seeds)
        {
            WasmText.ToBinary(text);
        }

        var random = new Random(seed);
        for (int round = 0; round < rounds; round++)
        {
            var text = new System.Text.StringBuilder(seeds[random.Next(seeds.Length)]);
            for (int change = random.Next(1, 6); change > 0 && text.Length > 1; change--)
            {
                int at = random.Next(text.Length);
                int length = Math.Min(random.Next(1, 40), text.Length - at);
                switch (random.Next(4))
                {
                    case 0:
                        text.Remove(at, length);
                        break;
                    case 1:
                        text.Insert(at, pieces[random.Next(pieces.Length)]);
                        break;
                    case 2:
                        text.Insert(random.Next(text.Length), text.ToString(at, length));
                        break;
                    default:
                        text[at] = (char)random.Next(128);
                        break;
                }
            }

            string damaged = text.ToString();
            try
            {
                WasmText.ToBinary(damaged);
            }
            catch (WasmException)
            {
            }
            catch (Exception e)
            {
                Assert.Fail($"round {round}, seed {seed}: {e}\n{damaged}");
            }
        }
    }
}

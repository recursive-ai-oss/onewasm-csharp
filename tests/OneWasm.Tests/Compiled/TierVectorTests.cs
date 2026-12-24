using System.Globalization;
using System.Runtime.Intrinsics;
using System.Text;
using RecursiveAI.OneWasm.Tests.Runtime;
using RecursiveAI.OneWasm.Vectors;

namespace RecursiveAI.OneWasm.Tests.Compiled;

/// <summary>Compiled vector code against the interpreter, bit for bit.</summary>
public class TierVectorTests
{
    // Lanes of every kind: NaNs quiet and signalling of both signs, infinities, both zeros, the ends of the
    // integer ranges, shuffle indexes and arbitrary bits.
    private static readonly ulong[] Halves =
    [
        0, ulong.MaxValue, 0x8000_0000_8000_0000, 0x7FFF_FFFF_7FFF_FFFF, 0x8000_8000_8000_8000,
        0x7FC0_0000_FFC0_0000, 0x7FA0_0001_FF80_0001, 0x7F80_0000_FF80_0000, 0x3F80_0000_BF00_0000,
        0x4F00_0000_CF00_0001, 0x7FF8_0000_0000_0000, 0xFFF8_0000_0000_0001, 0x7FF4_0000_0000_0000,
        0x7FF0_0000_0000_0000, 0xFFF0_0000_0000_0000, 0x8000_0000_0000_0000, 0x41E0_0000_0000_0000,
        0xC1E0_0000_0020_0000, 0x0706_0504_0302_0100, 0x1F1E_1110_800F_7F10, 0x0123_4567_89AB_CDEF,
    ];

    private static IEnumerable<VectorInstruction> Instructions => VectorTable.All;

    private static Vector128<byte> RandomVector(Random random) => Vector128.Create(Half(random), Half(random)).AsByte();

    private static ulong Half(Random random) =>
        random.Next(4) == 0 ? (ulong)random.NextInt64(long.MinValue, long.MaxValue) : Halves[random.Next(Halves.Length)];

    private static WasmValue RandomValue(WasmValueType type, Random random) =>
        type == WasmValueType.V128 ? WasmValue.FromVector128(RandomVector(random))
        : type == WasmValueType.I32 ? (WasmValue)(int)Half(random)
        : type == WasmValueType.I64 ? (WasmValue)(long)Half(random)
        : type == WasmValueType.F32 ? (WasmValue)BitConverter.UInt32BitsToSingle((uint)Half(random))
        : BitConverter.UInt64BitsToDouble(Half(random));

    // The constant instruction with a value's bits.
    private static string Constant(WasmValue value)
    {
        CultureInfo invariant = CultureInfo.InvariantCulture;
        if (value.Type == WasmValueType.V128)
        {
            Vector128<ulong> halves = value.AsVector128().AsUInt64();
            return string.Create(invariant, $"v128.const i64x2 0x{halves.GetElement(0):x} 0x{halves.GetElement(1):x}");
        }

        if (value.Type == WasmValueType.I32)
        {
            return string.Create(invariant, $"i32.const {value.AsInt32()}");
        }

        if (value.Type == WasmValueType.I64)
        {
            return string.Create(invariant, $"i64.const {value.AsInt64()}");
        }

        // Through an integer, so that every NaN keeps its bits.
        return value.Type == WasmValueType.F32
            ? string.Create(invariant, $"i32.const {BitConverter.SingleToInt32Bits(value.AsSingle())} f32.reinterpret_i32")
            : string.Create(invariant, $"i64.const {BitConverter.DoubleToInt64Bits(value.AsDouble())} f64.reinterpret_i64");
    }

    // A float constant instruction itself, where the text can spell the value.
    private static string FloatConstant(WasmValue value)
    {
        if (value.Type == WasmValueType.F32)
        {
            uint bits = BitConverter.SingleToUInt32Bits(value.AsSingle());
            return float.IsNaN(value.AsSingle())
                ? $"f32.const {(bits >> 31 == 0 ? "" : "-")}nan:0x{bits & 0x7F_FFFF:x}"
                : Constant(value);
        }

        if (value.Type == WasmValueType.F64)
        {
            ulong bits = BitConverter.DoubleToUInt64Bits(value.AsDouble());
            return double.IsNaN(value.AsDouble())
                ? $"f64.const {(bits >> 63 == 0 ? "" : "-")}nan:0x{bits & 0xF_FFFF_FFFF_FFFF:x}"
                : Constant(value);
        }

        return Constant(value);
    }

    private static string Immediates(VectorInstruction vector, Random random) => vector.Shape switch
    {
        VectorShape.Extract or VectorShape.Replace => $" {random.Next(vector.Lanes)}",
        VectorShape.Shuffle => " " + string.Join(' ', Enumerable.Range(0, 16).Select(_ => random.Next(32))),
        _ => "",
    };

    private static bool Computes(VectorInstruction vector) => vector.Shape
        is not (VectorShape.Load or VectorShape.Store or VectorShape.LoadLane or VectorShape.StoreLane or VectorShape.Const);

    private static (WasmInstance Interpreted, WasmInstance Compiled) Both(string text)
    {
        var interpreted = new WasmStore { ExecutionMode = WasmExecutionMode.InterpreterOnly };
        var compiled = new WasmStore { ExecutionMode = WasmExecutionMode.Eager, CompileInBackground = false };
        return (Wat.Load(text, store: interpreted), Wat.Load(text, store: compiled));
    }

    private static void Same(WasmInstance interpreted, WasmInstance compiled, string name, string what, params WasmValue[] arguments)
    {
        string expected = Outcome(interpreted, name, arguments);
        string actual = Outcome(compiled, name, arguments);
        Assert.True(expected == actual, $"{what}({string.Join(", ", arguments)}): interpreted {expected}, compiled {actual}");
        Assert.NotNull(compiled.GetFunction(name).Compiled);
    }

    private static string Outcome(WasmInstance instance, string name, WasmValue[] arguments)
    {
        try
        {
            return string.Join(", ", instance.GetFunction(name).Invoke(arguments).Select(Bits));
        }
        catch (WasmTrapException trap)
        {
            return trap.Kind.ToString();
        }
    }

    private static string Bits(WasmValue value) => $"{value.Type}:{value.RawLow:x16}:{value.RawHigh:x16}";

    [Fact]
    public void EveryComputationGivesTheInterpretersBits()
    {
        var random = new Random(1);
        foreach (VectorInstruction vector in Instructions.Where(Computes))
        {
            string immediates = Immediates(vector, random);
            var parameters = vector.Parameters.ToArray();
            var text = new StringBuilder("(module (func (export \"f\")");
            foreach (WasmValueType type in parameters)
            {
                text.Append(CultureInfo.InvariantCulture, $" (param {type})");
            }

            text.Append(CultureInfo.InvariantCulture, $" (result {vector.Result})");
            for (int i = 0; i < parameters.Length; i++)
            {
                text.Append(CultureInfo.InvariantCulture, $" local.get {i}");
            }

            text.Append(CultureInfo.InvariantCulture, $" {vector.Name}{immediates}))");
            (WasmInstance interpreted, WasmInstance compiled) = Both(text.ToString());
            for (int i = 0; i < 150; i++)
            {
                Same(interpreted, compiled, "f", vector.Name, [.. parameters.Select(t => RandomValue(t, random))]);
            }
        }
    }

    // Constant operands are what the .NET compiler may work out for itself.
    [Fact]
    public void EveryComputationOnConstantsGivesTheInterpretersBits()
    {
        var random = new Random(2);
        foreach (VectorInstruction vector in Instructions.Where(Computes))
        {
            var text = new StringBuilder("(module");
            var names = new List<string>();
            for (int i = 0; i < 24; i++)
            {
                names.Add($"f{i}");
                text.Append(CultureInfo.InvariantCulture, $" (func (export \"f{i}\") (result {vector.Result})");
                foreach (WasmValueType type in vector.Parameters)
                {
                    WasmValue value = RandomValue(type, random);
                    text.Append(' ').Append(i % 2 == 0 ? Constant(value) : FloatConstant(value));
                }

                text.Append(CultureInfo.InvariantCulture, $" {vector.Name}{Immediates(vector, random)})");
            }

            (WasmInstance interpreted, WasmInstance compiled) = Both(text.Append(')').ToString());
            foreach (string name in names)
            {
                Same(interpreted, compiled, name, vector.Name);
            }
        }
    }

    [Fact]
    public void EveryMemoryAccessIsTheInterpreters()
    {
        var random = new Random(3);
        foreach (VectorInstruction vector in Instructions.Where(v =>
            v.Shape is VectorShape.Load or VectorShape.Store or VectorShape.LoadLane or VectorShape.StoreLane))
        {
            bool takesVector = vector.Shape != VectorShape.Load;
            bool gives = vector.Result != default;
            int size = vector.Shape == VectorShape.Store ? 16 : 1 << vector.Align;
            foreach (int offset in (ReadOnlySpan<int>)[0, 1, 70_000])
            {
                string lane = vector.Shape is VectorShape.LoadLane or VectorShape.StoreLane
                    ? $" {random.Next(vector.Lanes)}"
                    : "";
                string text = "(module (memory (export \"m\") 1) (func (export \"f\") (param i32)"
                    + (takesVector ? " (param v128)" : "")
                    + (gives ? " (result v128)" : "")
                    + " local.get 0" + (takesVector ? " local.get 1" : "")
                    + $" {vector.Name} offset={offset}{lane}))";
                (WasmInstance interpreted, WasmInstance compiled) = Both(text);
                byte[] content = new byte[65536];
                random.NextBytes(content);
                content.CopyTo(interpreted.GetMemory("m").Buffer, 0);
                content.CopyTo(compiled.GetMemory("m").Buffer, 0);
                foreach (int address in (ReadOnlySpan<int>)
                    [0, 7, 65536 - size - offset, 65536 - size - offset + 1, 65535, 65536, -1, -size, int.MinValue])
                {
                    WasmValue[] arguments = takesVector
                        ? [address, WasmValue.FromVector128(RandomVector(random))]
                        : [address];
                    Same(interpreted, compiled, "f", $"{vector.Name} offset={offset}", arguments);
                    Assert.True(interpreted.GetMemory("m").Buffer.AsSpan().SequenceEqual(compiled.GetMemory("m").Buffer),
                        $"{vector.Name} offset={offset} at {address}: memory differs");
                }
            }
        }
    }

    // Vectors wherever a value can be, between values of one slot so that a wrong width shows.
    private const string Everywhere = """
        (module
          (type $mix (func (param i32 v128 i64 v128) (result v128 i32 v128)))
          (type $two (func (param v128 i32) (result i32 v128)))
          (import "h" "h" (func $host (param i32 v128) (result v128)))
          (global $g (mut v128) (v128.const i32x4 1 2 3 4))
          (global $n v128 (v128.const f32x4 nan:0x200001 -nan 1 -0))
          (table 4 funcref)
          (elem (i32.const 0) $mix $many)

          (func $mix (type $mix)
            (local i32 v128)
            local.get 1 local.get 3 i32x4.add local.set 5
            local.get 5
            local.get 0 local.get 2 i32.wrap_i64 i32.add
            local.get 3 local.get 1 i32x4.sub)

          ;; More parameters than a direct method takes.
          (func $many (type $mix) (local.get 1) (local.get 0) (local.get 3))
          (func $wide (param i32 v128 v128 v128 v128 v128 v128 v128 v128 v128 v128 v128 v128 v128 i32) (result v128)
            local.get 13 local.get 1 i8x16.sub local.get 0 local.get 14 i32.add i32x4.splat i32x4.add)

          (func $down (param i32 v128) (result v128)
            local.get 0
            (if (result v128)
              (then local.get 0 i32.const 1 i32.sub local.get 1 i32.const 3 i32x4.splat i32x4.add call $down
                    local.get 1 v128.xor)
              (else local.get 1)))

          (func (export "calls") (param v128 i32) (result v128 i32 v128)
            i32.const 7
            local.get 1 local.get 0 i64.const 5 global.get $g
            call $mix
            ;; (result v128 i32 v128) above an i32.
            local.get 0 i64.const 9 local.get 0
            local.set 0 drop
            v128.xor local.set 0
            local.set 1
            global.set $g
            local.get 1 i32.add local.set 1
            local.get 1 local.get 0 i64.const 11 global.get $n
            local.get 1 i32.const 1 i32.and call_indirect (type $mix)
            global.get $g v128.xor local.set 0
            local.get 1 i32.add local.set 1
            global.set $g
            i32.const 0 local.get 0 v128.const i64x2 1 2 v128.const i64x2 3 4 local.get 0 global.get $g global.get $n
            local.get 0 local.get 0 local.get 0 local.get 0 local.get 0 local.get 0 local.get 0 i32.const 2
            call $wide
            local.get 0 v128.xor local.set 0
            local.get 1 local.get 0 call $host
            local.get 1
            i32.const 5 local.get 0 call $down)

          (func (export "blocks") (param $n i32) (param $v v128) (result i32 v128 i64)
            (local $i i32) (local $sum v128) (local $odd v128) (local $count i64)
            local.get $v
            i32.const 100
            (loop $turn (type $two)
              ;; A vector and an i32 wait below a branch that moves others down over a gap.
              local.set $i
              local.set $odd
              i64.const 1 v128.const i64x2 9 9 i32.const 2
              (block $out (param i64 v128 i32) (result i32 v128)
                drop drop drop
                (block $skip (result i32 v128)
                  i64.const 77
                  local.get $i i32.const 1 i32.add
                  local.get $odd local.get $v i16x8.add
                  local.get $n i32.const 2 i32.rem_u
                  br_table $skip $out $skip))
              local.set $odd
              local.set $i
              local.get $sum local.get $odd i32x4.add local.set $sum
              local.get $odd local.get $sum local.get $n i32.const 1 i32.and select local.set $odd
              local.get $sum local.get $v local.get $n i32.const 4 i32.lt_u select (result v128) global.set $g
              local.get $count global.get $g i64x2.extract_lane 1 i64.add local.set $count
              local.get $odd
              local.get $i
              local.get $n i32.const 1 i32.sub local.tee $n
              i32.const 0 i32.gt_s
              br_if $turn
              local.set $i local.set $odd
              local.get $i local.get $odd)
            local.get $sum v128.xor
            local.get $count)

          (func (export "nested") (param $n i32) (result v128) (local $i i32) (local $acc v128)
            v128.const i32x4 1 1 1 1
            (loop $outer (param v128) (result v128)
              (local.set $i (i32.const 0))
              i32.const 7
              (loop $inner (param i32) (result i32)
                (local.set $acc (i32x4.add (local.get $acc) (i32x4.splat (local.get $i))))
                (local.tee $i (i32.add (local.get $i) (i32.const 1)))
                i32.const 20 i32.lt_u
                br_if $inner)
              i32x4.splat i32x4.add
              (br_if $outer (i32.gt_s (local.tee $n (i32.sub (local.get $n) (i32.const 1))) (i32.const 0))))
            local.get $acc i32x4.add))
        """;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void VectorsGoEverywhereAsInTheInterpreter(bool atLoops)
    {
        WasmStore interpreter = new() { ExecutionMode = WasmExecutionMode.InterpreterOnly };
        WasmStore compiled = atLoops
            ? new()
            {
                ExecutionMode = WasmExecutionMode.Auto,
                CompileInBackground = false,
                CallThreshold = int.MaxValue,
                CompileLoopsAtOnce = true,
            }
            : new() { ExecutionMode = WasmExecutionMode.Eager, CompileInBackground = false };
        WasmInstance expected = Load(interpreter);
        WasmInstance actual = Load(compiled);
        var random = new Random(4);
        for (int i = 0; i < 12; i++)
        {
            WasmValue vector = WasmValue.FromVector128(RandomVector(random));
            foreach ((string name, WasmValue[] arguments) in new (string, WasmValue[])[]
            {
                ("calls", [vector, i]), ("blocks", [i, vector]), ("nested", [i]),
            })
            {
                Assert.Equal(Outcome(expected, name, arguments), Outcome(actual, name, arguments));
            }
        }

        Assert.Equal(interpreter.RemainingWork, compiled.RemainingWork);
        if (atLoops)
        {
            foreach (string name in (ReadOnlySpan<string>)["blocks", "nested"])
            {
                Assert.Contains(actual.GetFunction(name).Code!.Tiering.Loops!, loop => loop?.Body is not null);
            }
        }
        else
        {
            foreach (string name in (ReadOnlySpan<string>)["calls", "blocks", "nested"])
            {
                Assert.NotNull(actual.GetFunction(name).Compiled);
            }
        }

        static WasmInstance Load(WasmStore store)
        {
            WasmFunction host = store.CreateFunction(
                new WasmFunctionType([WasmValueType.I32, WasmValueType.V128], [WasmValueType.V128]),
                (_, arguments, results) => results[0] = WasmValue.FromVector128(
                    arguments[1].AsVector128() + Vector128.Create((byte)arguments[0].AsInt32())));
            return Wat.Load(Everywhere, new WasmImports().Add("h", "h", host), store);
        }
    }
}

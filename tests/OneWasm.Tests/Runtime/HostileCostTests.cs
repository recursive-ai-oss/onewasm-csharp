using System.Diagnostics;
using System.Text;
using RecursiveAI.OneWasm.Text;

namespace RecursiveAI.OneWasm.Tests.Runtime;

public class HostileCostTests
{
    // A million divisions to a turn: a thousand turns, after which the clock used to be read, take seconds.
    [Theory]
    [InlineData(WasmExecutionMode.InterpreterOnly)]
    [InlineData(WasmExecutionMode.Eager)]
    public void TheTimeLimitDoesNotWaitForLongLoopTurns(WasmExecutionMode mode)
    {
        string body = new StringBuilder().Insert(0, "local.get 0 local.get 0 i64.div_u local.set 0 ", 1_000_000).ToString();
        var store = new WasmStore(new WasmLimits { MaxExecutionTime = TimeSpan.FromMilliseconds(200) }) { ExecutionMode = mode };
        WasmInstance instance = Wat.Load($"(module (func (export \"f\") (local i64) i64.const 1 local.set 0 (loop {body} br 0)))", store: store);

        for (int i = 0; i < 2; i++)
        {
            long start = Stopwatch.GetTimestamp();
            Assert.Equal(WasmLimitKind.Time, Assert.Throws<WasmLimitException>(() => instance.GetFunction("f").Invoke()).Kind);
            Assert.InRange(Stopwatch.GetElapsedTime(start), TimeSpan.FromMilliseconds(190), TimeSpan.FromSeconds(10));
        }
    }

    // Work of every size: calls, loop turns, a br_table, growth and long fills, several checkpoints apart and
    // within one.
    private const string Mixed = """
        (module
          (memory 1)
          (func $leaf (param i32) (result i32) local.get 0 i32.const 1 i32.add)
          (func $turns (param i32) (local i32)
            (loop $l (local.set 1 (call $leaf (local.get 1))) (br_if $l (i32.lt_u (local.get 1) (local.get 0)))))
          (func $table (param i32)
            (loop $l
              (block $out
                (local.set 0 (i32.sub (local.get 0) (i32.const 1)))
                (br_table $out $l (i32.ne (local.get 0) (i32.const 0))))))
          (func (export "f")
            (local i32)
            (loop $again
              (call $turns (i32.const 777))
              (drop (memory.grow (i32.const 200)))
              (call $table (i32.const 1234))
              (memory.fill (i32.const 0) (i32.const 0) (i32.const 3000000))
              (call $turns (i32.const 20000))
              (br_if $again (i32.lt_u (local.tee 0 (i32.add (local.get 0) (i32.const 1))) (i32.const 6))))))
        """;

    [Theory]
    [InlineData(1)]
    [InlineData(1000)]
    [InlineData(9973)]
    [InlineData(500_000)]
    public void EveryModeMakesTheSameCheckpoints(int interval)
    {
        List<long> expected = Checkpoints(WasmExecutionMode.InterpreterOnly, interval);
        Assert.NotEmpty(expected);
        Assert.Equal(expected, Checkpoints(WasmExecutionMode.Eager, interval));
        Assert.Equal(expected, Checkpoints(WasmExecutionMode.Auto, interval));
    }

    // The work left at each checkpoint and at the end.
    private static List<long> Checkpoints(WasmExecutionMode mode, int interval)
    {
        const long Budget = 1L << 40;
        var store = new WasmStore { ExecutionMode = mode, CheckpointInterval = interval };
        WasmInstance instance = Wat.Load(Mixed, store: store);
        var seen = new List<long>();
        store.RemainingWork = Budget;
        store.Checkpoint = () => seen.Add(Budget - store.RemainingWork);
        for (int i = 0; i < 3; i++)
        {
            instance.GetFunction("f").Invoke();
        }

        seen.Add(Budget - store.RemainingWork);
        return seen;
    }

    // A million labels of 1,000 values each: a billion comparisons, if each label is looked at again, which takes
    // seconds. The bounds leave a busy machine several times what it needs otherwise.
    [Fact]
    public void ABranchTableOverLongLabelsIsQuickToCheck()
    {
        const int Values = 1000;
        string results = string.Concat(Enumerable.Repeat(" i32", Values));
        string constants = string.Concat(Enumerable.Repeat("i32.const 7 ", Values));
        string labels = string.Concat(Enumerable.Repeat("0 ", 1_000_000));
        byte[] module = WasmText.ToBinary($"(module (func (export \"f\") (result{results}) {constants} i32.const 0 br_table {labels}))");
        WasmModule.Compile(WasmText.ToBinary("(module)"));

        long start = Stopwatch.GetTimestamp();
        WasmModule compiled = WasmModule.Compile(module);
        Assert.InRange(Stopwatch.GetElapsedTime(start), TimeSpan.Zero, TimeSpan.FromSeconds(1));

        // The translation at the first call walks the same labels.
        var store = new WasmStore { ExecutionMode = WasmExecutionMode.InterpreterOnly };
        WasmFunction function = store.Instantiate(compiled).GetFunction("f");

        start = Stopwatch.GetTimestamp();
        WasmValue[] returned = function.Invoke();
        Assert.InRange(Stopwatch.GetElapsedTime(start), TimeSpan.Zero, TimeSpan.FromSeconds(2));
        Assert.All(returned, value => Assert.Equal(7, value.AsInt32()));
    }
}

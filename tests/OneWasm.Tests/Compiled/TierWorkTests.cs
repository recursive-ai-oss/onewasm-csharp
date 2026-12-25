using System.Text;
using RecursiveAI.OneWasm.Tests.Runtime;

namespace RecursiveAI.OneWasm.Tests.Compiled;

/// <summary>
/// Long code, which is charged inside its stretches as well as at calls and loop turns, has to be charged at the
/// same places however it runs: a run recorded in one execution mode is replayed in any other.
/// </summary>
public class TierWorkTests
{
    private const string Step = "local.get 0 i32.const 13 i32.mul i32.const 7 i32.add i32.const 1000003 i32.rem_u local.set 0 ";

    private static string Times(string text, int n) => new StringBuilder(text.Length * n).Insert(0, text, n).ToString();

    // $progress counts the pieces done, so that where a budget ends a run shows. The vector and exception code is
    // here so that it stays covered when it is compiled.
    private static readonly string Module = $"""
        (module
          (type $unary (func (param i32) (result i32)))
          (import "h" "wait" (func $wait))
          (tag $t (param i32))
          (table 1 funcref)
          (elem (i32.const 0) $straight)
          (global $progress (mut i32) (i32.const 0))
          (func $done global.get $progress i32.const 1 i32.add global.set $progress)
          (func $straight (param i32) (result i32) {Times(Step, 60)} local.get 0)
          (func $branchy (param i32) (result i32)
            (block (block (block
              (br_table 0 1 2 (i32.rem_u (local.get 0) (i32.const 3))))
              {Times(Step, 30)})
              (if (i32.and (local.get 0) (i32.const 1)) (then {Times(Step, 40)}) (else {Times(Step, 5)})))
            {Times(Step, 20)} local.get 0)
          (func $tail (param i32 i32) (result i32)
            local.get 1 i32.eqz if local.get 0 return end
            {Times(Step, 25)}
            local.get 0 local.get 1 i32.const 1 i32.sub return_call $tail)
          (func $loop (param i32) (result i32) (local i32 i32)
            (loop $l {Times(Step, 45)} (local.set 2 (i32.add (local.get 2) (local.get 0)))
              (br_if $l (i32.lt_u (local.tee 1 (i32.add (local.get 1) (i32.const 1))) (i32.const 20))))
            local.get 2)
          (func $vectors (param i32) (result i32) (local v128)
            local.get 0 i32x4.splat local.set 1
            {Times("local.get 1 local.get 1 i32x4.add local.set 1 ", 80)} local.get 1 i32x4.extract_lane 0)
          (func $throws (param i32) (result i32)
            (block $caught (result i32)
              (try_table (catch $t $caught) {Times(Step, 30)} local.get 0 throw $t)
              unreachable))
          (func (export "f") (param i32) (result i32) (local i32)
            (loop $again
              local.get 0 call $straight call $done local.set 0
              local.get 0 call $branchy call $done local.set 0
              local.get 0 i32.const 0 call_indirect (type $unary) call $done local.set 0
              local.get 0 i32.const 5 call $tail call $done local.set 0
              local.get 0 call $loop call $done local.set 0
              local.get 0 call $vectors call $done local.set 0
              local.get 0 call $throws call $done local.set 0
              call $wait
              {Times(Step, 100)}
              (br_if $again (i32.lt_u (local.tee 1 (i32.add (local.get 1) (i32.const 1))) (i32.const 4))))
            local.get 0)
          (func (export "progress") (result i32) global.get $progress))
        """;

    public enum Way
    {
        Interpreted,
        Compiled,
        Automatic,
        AtLoops,
    }

    private static (WasmStore Store, WasmInstance Instance) Load(Way way, bool pause)
    {
        var store = new WasmStore
        {
            ExecutionMode = way switch
            {
                Way.Interpreted => WasmExecutionMode.InterpreterOnly,
                Way.Compiled => WasmExecutionMode.Eager,
                _ => WasmExecutionMode.Auto,
            },
            CompileLoopsAtOnce = way == Way.AtLoops,
            CompileInBackground = false,
        };
        WasmFunction wait = store.CreateFunction(new WasmFunctionType([], []), (caller, _, _) =>
        {
            if (pause && caller.Store.CanSuspend)
            {
                caller.Store.Suspend(caller.Store);
            }
        });
        wait.Suspends = pause;
        return (store, Wat.Load(Module, new WasmImports().Add("h", "wait", wait), store));
    }

    // Runs "f" three times, giving what is left of the budget at each checkpoint and at the end, the results, and
    // how far a run that the budget ended got.
    private static List<long> Trace(Way way, bool pause, long budget, int interval)
    {
        (WasmStore store, WasmInstance instance) = Load(way, pause);
        var seen = new List<long>();
        store.CheckpointInterval = interval;
        store.RemainingWork = budget;
        store.Checkpoint = () => seen.Add(store.RemainingWork);
        try
        {
            for (int i = 0; i < 3; i++)
            {
                var results = new WasmValue[1];
                WasmStore.PausedCall? paused = store.Invoke(
                    instance.GetFunction("f"), [WasmValue.FromInt32(i)], results, suspendable: pause);
                while (paused is not null)
                {
                    paused = store.Resume(paused, [], null, results);
                }

                seen.Add(results[0].AsInt32());
            }

            seen.Add(store.RemainingWork);
        }
        catch (WasmLimitException e)
        {
            Assert.Equal(WasmLimitKind.Work, e.Kind);
            seen.Add(-1);
        }

        store.Checkpoint = null;
        store.RemainingWork = long.MaxValue;
        seen.Add(instance.Call("progress").AsInt32());
        return seen;
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(false, 97)]
    [InlineData(true, 1)]
    [InlineData(true, 97)]
    public void EveryModeMakesTheSameCheckpoints(bool pause, int interval)
    {
        List<long> expected = Trace(Way.Interpreted, pause, 1L << 40, interval);
        Assert.Equal(84, expected[^1]);
        foreach (Way way in new[] { Way.Compiled, Way.Automatic, Way.AtLoops })
        {
            Assert.Equal(expected, Trace(way, pause, 1L << 40, interval));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ABudgetEndsEveryModeAtTheSamePlace(bool pause)
    {
        const long Budget = 1L << 40;
        List<long> whole = Trace(Way.Interpreted, pause, Budget, 1 << 30);
        long needed = Budget - whole[^2];
        for (long budget = 1; budget < needed; budget += Math.Max(1, needed / 60))
        {
            List<long> expected = Trace(Way.Interpreted, pause, budget, 50);
            Assert.Equal(-1, expected[^2]);
            foreach (Way way in new[] { Way.Compiled, Way.Automatic, Way.AtLoops })
            {
                Assert.Equal(expected, Trace(way, pause, budget, 50));
            }
        }
    }

    // The tests above compare nothing if nothing is compiled: $straight, $branchy and $loop.
    [Fact]
    public void LongCodeIsCompiled()
    {
        (_, WasmInstance instance) = Load(Way.Compiled, pause: false);
        instance.Call("f", WasmValue.FromInt32(1));
        Assert.NotNull(instance.Functions[2].Compiled);
        Assert.NotNull(instance.Functions[3].Compiled);
        Assert.NotNull(instance.Functions[5].Compiled);
    }
}

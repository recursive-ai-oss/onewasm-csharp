using RecursiveAI.OneWasm.Tests.Runtime;

namespace RecursiveAI.OneWasm.Tests.Compiled;

/// <summary>Calls that pause, in a module whose other calls go straight from compiled code to compiled code.</summary>
public class TierPauseTests
{
    // $r, $q and $p call only each other; everything from $c up can be on the stack at a pause.
    private const string Chain = """
        (module
          (type $t (func (param i32) (result i32)))
          (import "h" "wait" (func $wait (result i32)))
          (table 1 funcref)
          (elem (i32.const 0) $a)
          (func $r (param i32) (result i32) local.get 0 i32.const 1 i32.add)
          (func $q (param i32) (result i32) local.get 0 call $r call $r)
          (func $p (param i32) (result i32) local.get 0 call $q call $q)
          (func $c (param i32) (result i32) local.get 0 call $wait i32.add)
          (func $b (param i32) (result i32) local.get 0 call $p call $c)
          (func $a (param i32) (result i32) local.get 0 call $b i32.const 10 i32.mul)
          (func (export "direct") (param i32) (result i32) local.get 0 call $a)
          (func (export "indirect") (param i32) (result i32) local.get 0 i32.const 0 call_indirect (type $t))
          (func (export "loop") (param i32) (result i32) (local i32 i32)
            (local.set 1 (i32.const 3))
            (loop
              (local.set 2 (i32.add (local.get 2) (call $a (local.get 0))))
              (br_if 0 (local.tee 1 (i32.sub (local.get 1) (i32.const 1)))))
            local.get 2))
        """;

    // With warm, every function is compiled by ordinary calls first, so that the pausable ones find direct methods.
    [Theory]
    [InlineData(WasmExecutionMode.InterpreterOnly, false, false)]
    [InlineData(WasmExecutionMode.Eager, false, false)]
    [InlineData(WasmExecutionMode.Eager, true, false)]
    [InlineData(WasmExecutionMode.Eager, false, true)]
    [InlineData(WasmExecutionMode.Eager, true, true)]
    public void DirectCallsNeverStandAboveAPause(WasmExecutionMode mode, bool warm, bool atLoops)
    {
        var store = new WasmStore { ExecutionMode = mode, CompileLoopsAtOnce = atLoops, CompileInBackground = false };
        var awaited = new object();
        int pauses = 0;
        WasmFunction wait = store.CreateFunction(new WasmFunctionType([], [WasmValueType.I32]), (caller, _, results) =>
        {
            if (caller.Store.CanSuspend)
            {
                pauses++;
                caller.Store.Suspend(awaited);
            }
            else
            {
                results[0] = WasmValue.FromInt32(1);
            }
        });
        wait.Suspends = true;
        WasmInstance instance = Wat.Load(Chain, new WasmImports().Add("h", "wait", wait), store);
        if (warm)
        {
            for (int i = 0; i < 3; i++)
            {
                Assert.Equal(70, instance.Call("direct", WasmValue.FromInt32(2)).AsInt32());
                Assert.Equal(70, instance.Call("indirect", WasmValue.FromInt32(2)).AsInt32());
                Assert.Equal(210, instance.Call("loop", WasmValue.FromInt32(2)).AsInt32());
            }
        }

        foreach ((string name, int times) in ((string, int)[])[("direct", 1), ("indirect", 1), ("loop", 3), ("direct", 1)])
        {
            var results = new WasmValue[1];
            WasmStore.PausedCall? paused = store.Invoke(
                instance.GetFunction(name), [WasmValue.FromInt32(2)], results, suspendable: true);
            for (int i = 0; i < times; i++)
            {
                Assert.NotNull(paused);
                Assert.Same(awaited, paused.Awaited);
                paused = store.Resume(paused, [WasmValue.FromInt32(5)], null, results);
            }

            Assert.Null(paused);
            Assert.Equal(110 * times, results[0].AsInt32());
        }

        Assert.Equal(6, pauses);

        // What cannot be at a pause is compiled and calls itself directly; without ordinary calls, nothing else is.
        bool compiling = mode == WasmExecutionMode.Eager;
        for (int function = 1; function <= 3; function++)
        {
            Assert.Equal(compiling, instance.Functions[function].Compiled is not null);
        }

        for (int function = 4; function < instance.Functions.Length; function++)
        {
            if (!warm)
            {
                Assert.Null(instance.Functions[function].Compiled);
            }
            else
            {
                Assert.Equal(compiling, instance.Functions[function].Compiled is not null);
            }
        }
    }

    // The walk that finds which functions may pause is of all the module's code, most of which may never run.
    [Fact]
    public void FindingWhatMayPauseCanBeStopped()
    {
        WasmModule module = WasmModule.Compile(RecursiveAI.OneWasm.Text.WasmText.ToBinary($"""
            (module
              (func (export "run") (result i32) i32.const 7)
              (func {string.Concat(Enumerable.Repeat("nop ", 3_000_000))}))
            """));
        var results = new WasmValue[1];

        // No work reaches a checkpoint and neither does translating "run", so only the walk calls it.
        (WasmStore Store, WasmInstance Instance) New()
        {
            var store = new WasmStore { ExecutionMode = WasmExecutionMode.Eager, CheckpointInterval = int.MaxValue };
            return (store, store.Instantiate(module));
        }

        int Looks(WasmStore store, WasmInstance instance)
        {
            int looks = 0;
            store.Checkpoint = () => looks++;
            Assert.Null(store.Invoke(instance.GetFunction("run"), [], results, suspendable: true));
            Assert.Equal(7, results[0].AsInt32());
            return looks;
        }

        (WasmStore store, WasmInstance instance) = New();
        int stopped = 0;
        store.Checkpoint = () =>
        {
            stopped++;
            throw new TimeoutException();
        };
        Assert.Throws<TimeoutException>(
            () => store.Invoke(instance.GetFunction("run"), [], results, suspendable: true));
        Assert.Equal(1, stopped);
        Assert.False(instance.PausesKnown);

        // Nothing was kept of the walk that stopped: the next one is whole. A store that finds the answer known
        // is called as often, and can be stopped there too.
        int whole = Looks(store, instance);
        Assert.InRange(whole, 2, 4);
        Assert.False(instance.Pauses![0]);
        (WasmStore second, WasmInstance other) = New();
        Assert.Equal(whole, Looks(second, other));
        Assert.Same(instance.Pauses, other.Pauses);
    }
}

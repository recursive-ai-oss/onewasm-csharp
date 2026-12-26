using System.Runtime.ExceptionServices;
using RecursiveAI.OneEcma;
using RecursiveAI.OneWasm.Text;

namespace RecursiveAI.OneWasm.JavaScript.Tests;

/// <summary>Script and the WebAssembly it runs share one budget of the engine's.</summary>
public class BudgetTests
{
    private const string Guest = """
        (module
          (type $v (func))
          (import "m" "host" (func $host (param i32)))
          (import "m" "wait" (func $wait))
          (memory (export "memory") 1)
          (type $box (struct (field i64) (field i64)))
          (func $leaf)
          (func (export "one"))
          (func (export "spin") (param $n i32)
            (loop $again
              (call $leaf)
              (br_if $again (local.tee $n (i32.sub (local.get $n) (i32.const 1))))))
          (func (export "forever") (loop $again (br $again)))
          (func (export "out") (param i32) (call $host (local.get 0)))
          (func (export "grow") (param i32) (result i32) (memory.grow (local.get 0)))
          (func (export "objects") (param $n i32)
            (loop $again
              (drop (struct.new_default $box))
              (br_if $again (local.tee $n (i32.sub (local.get $n) (i32.const 1))))))
          (func $deep (export "pause") (param $n i32)
            (if (local.get $n)
              (then (call $deep (i32.sub (local.get $n) (i32.const 1))))
              (else (call $wait)))))
        """;

    private const string Setup = """
        let host = () => {};
        const x = new WebAssembly.Instance(new WebAssembly.Module(guest), { m: {
          host: a => host(a),
          wait: new WebAssembly.Suspending(() => 0),
        } }).exports;
        """;

    private static void Configure(ScriptEngine engine, WasmExecutionMode mode) => WasmJavaScript.Install(
        engine.MainRealm, new WasmJavaScriptOptions { ExecutionMode = mode, PromiseIntegration = true });

    private static ScriptEngine Engine(EngineLimits limits, WasmExecutionMode mode = WasmExecutionMode.Auto)
    {
        var engine = new ScriptEngine(new ScriptEngineOptions { Configure = e => Configure(e, mode), Limits = limits });
        Run(engine, $"var guest = new Uint8Array([{string.Join(',', WasmText.ToBinary(Guest))}]);");
        Run(engine, Setup);
        return engine;
    }

    private static string Run(ScriptEngine engine, string script) =>
        engine.ToDisplayString(engine.Evaluate(script, cancellationToken: TestContext.Current.CancellationToken));

    // Script must not be able to go on past a limit, whichever side reached it.
    private static LimitKind Ends(ScriptEngine engine, string script)
    {
        JsLimitException limit = Assert.Throws<JsLimitException>(
            () => Run(engine, $"try {{ {script} }} catch (e) {{}} finally {{ globalThis.after = true; }}"));
        return limit.Kind;
    }

    // The least step budget with which the script ends.
    private static long Steps(string script, WasmExecutionMode mode)
    {
        long low = 1, high = 1_000_000;
        while (low < high)
        {
            long middle = (low + high) / 2;
            try
            {
                ScriptEngine engine = Engine(new EngineLimits { Fuel = 1_000_000 }, mode);
                engine.RunWithBudget(() =>
                {
                    Run(engine, $"for (let i = 0; i < {1_000_000 - middle}; i++) {{}}");
                    Run(engine, script);
                });
                high = middle;
            }
            catch (JsLimitException)
            {
                low = middle + 1;
            }
        }

        return low;
    }

    [Theory]
    [InlineData("x.spin(200000)")]
    [InlineData("for (let i = 0; i < 200000; i++) x.one()")]
    [InlineData("host = n => { if (n) x.out(n - 1); else x.spin(100000) }; x.spin(100000); x.out(20)")]
    [InlineData("WebAssembly.promising(x.spin)(200000)")]
    public void BothTiersUseTheSameSteps(string script)
    {
        long interpreted = Steps(script, WasmExecutionMode.InterpreterOnly);

        Assert.InRange(interpreted, 200_000, 900_000);
        Assert.Equal(interpreted, Steps(script, WasmExecutionMode.Eager));
    }

    [Theory]
    [InlineData("x.spin(1000000000)")]
    [InlineData("x.forever()")]
    [InlineData("for (;;) x.one()")]
    [InlineData("for (let i = 0; i < 100; i++) x.spin(2000)")]
    [InlineData("for (let i = 0; i < 70000; i++) {} x.spin(70000)")]
    [InlineData("x.spin(70000); for (let i = 0; i < 70000; i++) {}")]
    [InlineData("host = () => { for (;;) {} }; x.out(0)")]
    [InlineData("host = () => x.forever(); x.out(0)")]
    public void TheStepBudgetEndsTheRunWhereverItIsUsed(string script)
    {
        foreach (WasmExecutionMode mode in (WasmExecutionMode[])[WasmExecutionMode.InterpreterOnly, WasmExecutionMode.Eager])
        {
            ScriptEngine engine = Engine(new EngineLimits { Fuel = 100_000 }, mode);

            Assert.Equal(LimitKind.Fuel, Ends(engine, script));
        }
    }

    // Recursion between the two sides goes as deep as the thread allows.
    [Fact]
    public void RecursionBetweenTheTwoSidesEndsInARangeErrorScriptCanCatch()
    {
        foreach (WasmExecutionMode mode in (WasmExecutionMode[])[WasmExecutionMode.InterpreterOnly, WasmExecutionMode.Eager])
        {
            ScriptEngine engine = Engine(new EngineLimits(), mode);

            Assert.Equal("RangeError", Run(engine, "host = () => x.out(0); try { x.out(0) } catch (e) { e.name }"));
        }
    }

    // Each level makes an exception of its own on the way out, and pays for its own part of the unwinding only.
    [Fact]
    public void ARangeErrorFromThousandsOfLevelsBetweenTheTwoSidesCanBeCaught()
    {
        foreach (WasmExecutionMode mode in (WasmExecutionMode[])[WasmExecutionMode.InterpreterOnly, WasmExecutionMode.Eager])
        {
            OnADeepStack(() =>
            {
                ScriptEngine engine = Engine(new EngineLimits(), mode);

                Assert.Equal("RangeError 4000", Run(engine, """
                    let levels = 0;
                    host = () => { if (++levels === 4000) throw new RangeError(); x.out(0); };
                    try { x.out(0) } catch (e) { e.name + ' ' + levels }
                    """));
            });
        }
    }

    // What a growth has charged when a stop ends it is given back, though the engine has been told to stop.
    [Fact]
    public void AGrowthThatAnInterruptEndsGivesBackItsCharge()
    {
        static void Configure(ScriptEngine e) => WasmJavaScript.Install(e.MainRealm);
        var engine = new ScriptEngine(new ScriptEngineOptions
        {
            Configure = Configure,
            Limits = new EngineLimits { MaxAllocatedBytes = 100 << 20 },
        });
        Run(engine, "const memory = new WebAssembly.Memory({ initial: 300 });");

        // A growth this large looks for a stop while it copies: the interrupt comes then, after the charge.
        WasmStore store = WasmJavaScript.StoreOf(engine);
        Action look = store.Checkpoint!;
        bool interrupt = true;
        store.Checkpoint = () =>
        {
            // Only once the store holds the new size.
            if (interrupt && store.Account.Bytes > 30 << 20)
            {
                engine.Interrupt();
            }

            look();
        };
        for (int i = 0; i < 6; i++)
        {
            Assert.Throws<JsLimitException>(() => Run(engine, "memory.grow(300)"));
            engine.ClearInterrupt();
        }

        interrupt = false;
        Assert.Equal("300", Run(engine, "memory.grow(300)"));
        if (engine.RecordLog.NotReplayableReason is null)
        {
            ReplayResult replay = ScriptEngine.Replay(
                engine.RecordLog, new ReplayOptions { Configure = Configure }, TestContext.Current.CancellationToken);
            Assert.Null(replay.Divergence);
        }
    }

    private static void OnADeepStack(Action action)
    {
        ExceptionDispatchInfo? failed = null;
        var thread = new Thread(
            () =>
            {
                try
                {
                    action();
                }
                catch (Exception error)
                {
                    failed = ExceptionDispatchInfo.Capture(error);
                }
            },
            256 << 20);
        thread.Start();
        thread.Join();
        failed?.Throw();
    }

    [Theory]
    [InlineData("x.forever()")]
    [InlineData("host = () => x.forever(); x.out(0)")]
    [InlineData("host = () => { for (;;) x.one() }; x.out(0)")]
    public void TerminateAndTheClockStopNestedCalls(string script)
    {
        foreach (WasmExecutionMode mode in (WasmExecutionMode[])[WasmExecutionMode.InterpreterOnly, WasmExecutionMode.Eager])
        {
            const long Endless = long.MaxValue / 4;
            // The wall clock starts once the engine is set up, which on a busy machine can take longer.
            var limits = new EngineLimits { Fuel = Endless };
            ScriptEngine timed = Engine(limits, mode);
            limits.WallClockMs = 200;
            JsLimitException late = Assert.Throws<JsLimitException>(() => timed.RunWithBudget(() => Run(timed, script)));
            Assert.Equal(LimitKind.WallClock, late.Kind);

            ScriptEngine engine = Engine(new EngineLimits { Fuel = Endless }, mode);
            using var stop = new Timer(_ => engine.Terminate(), null, 100, Timeout.Infinite);
            Assert.Equal(LimitKind.Terminated, Assert.Throws<JsLimitException>(() => Run(engine, script)).Kind);
        }
    }

    [Theory]
    [InlineData("new WebAssembly.Memory({ initial: 640 }); new ArrayBuffer(40 << 20)")]
    [InlineData("new ArrayBuffer(40 << 20); new WebAssembly.Memory({ initial: 640 })")]
    [InlineData("new ArrayBuffer(40 << 20); x.grow(640)")]
    [InlineData("new ArrayBuffer(40 << 20); new WebAssembly.Memory({ initial: 1 }).grow(640)")]
    [InlineData("x.grow(640); new ArrayBuffer(40 << 20)")]
    [InlineData("new ArrayBuffer(40 << 20); new WebAssembly.Table({ element: 'anyfunc', initial: 4000000 })")]
    [InlineData("new ArrayBuffer(40 << 20); x.objects(1000000)")]
    [InlineData("x.objects(1000000); new ArrayBuffer(40 << 20)")]
    [InlineData("new ArrayBuffer(63 << 20); host = () => x.grow(32); x.out(0)")]
    public void TheAllocationBudgetIsOneForBoth(string script)
    {
        ScriptEngine engine = Engine(new EngineLimits { MaxAllocatedBytes = 64 << 20 });

        Assert.Equal(LimitKind.Memory, Ends(engine, script));
    }

    [Fact]
    public void MemoryIsChargedOnce()
    {
        ScriptEngine engine = Engine(new EngineLimits { MaxAllocatedBytes = 64 << 20 });

        // 40 MiB, seen by script as buffers at each size: twice that would not fit.
        Assert.Equal("41943040", Run(engine, "for (let i = 0; i < 10; i++) { x.grow(64); x.memory.buffer; } new ArrayBuffer(16 << 20); x.memory.buffer.byteLength - 65536"));
        Assert.Equal("TypeError", Run(engine, "try { x.memory.buffer.transfer() } catch (e) { e.name }"));
    }

    [Fact]
    public void AResumedCallPaysForTheNextPause()
    {
        ScriptEngine engine = Engine(new EngineLimits { MaxAllocatedBytes = 16 << 20, Fuel = long.MaxValue / 4 });

        // A thousand frames make a pause of some 50 KB: 2,000 of them, each counted anew, would be 100 MB.
        Run(engine, "var done = 0; (async () => { const pause = WebAssembly.promising(x.pause); for (; done < 2000; done++) await pause(1000); })()");

        Assert.Equal("2000", Run(engine, "done"));
    }

    [Theory]
    [InlineData("out = x.grow(2); x.spin(70000); out += x.memory.buffer.byteLength")]
    [InlineData("const m = new WebAssembly.Memory({ initial: 100 }); for (let i = 0; i < 5; i++) m.grow(1); out = m.buffer.byteLength")]
    [InlineData("x.objects(10000); WebAssembly.promising(x.pause)(10).then(() => WebAssembly.promising(x.spin)(100000)).then(() => out = 'resumed')")]
    [InlineData("WebAssembly.instantiate(guest, { m: { host: a => a, wait: () => 0 } }).then(r => { r.instance.exports.spin(100000); out = 'compiled' })")]
    public void AChargedRunReplays(string script)
    {
        // Recorded compiled and replayed interpreted: a replay refuses a charge that differs by one.
        ScriptEngine engine = Engine(new EngineLimits(), WasmExecutionMode.Eager);
        Run(engine, $"var out; {script}");
        string recorded = Run(engine, "String(out)");

        Assert.Null(engine.RecordLog.NotReplayableReason);
        ReplayResult replay = ScriptEngine.Replay(
            engine.RecordLog,
            new ReplayOptions { Configure = e => Configure(e, WasmExecutionMode.InterpreterOnly) },
            TestContext.Current.CancellationToken);
        Assert.Null(replay.Exception);
        Assert.Null(replay.Limit);
        Assert.Equal(recorded, replay.Value.AsString);
    }

    [Theory]
    [InlineData(WasmExecutionMode.InterpreterOnly, WasmExecutionMode.Eager)]
    [InlineData(WasmExecutionMode.Eager, WasmExecutionMode.InterpreterOnly)]
    public void ARunWithExceptionsReplaysInTheOtherTier(WasmExecutionMode recorded, WasmExecutionMode replayed)
    {
        byte[] thrower = WasmText.ToBinary("""
            (module (tag $e (param i32))
              (func $g (throw $e (i32.const 7)))
              (func $f (call $g))
              (func (export "caught") (block $h (result i32) (try_table (catch $e $h) (call $f)) (i32.const 0)) (drop))
              (func (export "kept") (block $h (result exnref) (try_table (catch_all_ref $h) (call $f)) (unreachable)) (drop))
              (func (export "leaves") (call $f)))
            """);
        ScriptEngine engine = Engine(new EngineLimits(), recorded);
        string value = Run(engine, $"""
            const t = new WebAssembly.Instance(new WebAssembly.Module(new Uint8Array([{string.Join(',', thrower)}]))).exports;
            let left = 0;
            for (let i = 0; i < 3; i++) {"{"} t.caught(); t.kept(); try {"{"} t.leaves() {"}"} catch (e) {"{"} left++ {"}"} {"}"}
            String(left)
            """);

        Assert.Null(engine.RecordLog.NotReplayableReason);
        ReplayResult replay = ScriptEngine.Replay(
            engine.RecordLog, new ReplayOptions { Configure = e => Configure(e, replayed) }, TestContext.Current.CancellationToken);
        Assert.Null(replay.Exception);
        Assert.Null(replay.Limit);
        Assert.Equal(value, replay.Value.AsString);
    }

    [Fact]
    public void GrowingAMemoryFromScriptCostsWork()
    {
        ScriptEngine engine = Engine(new EngineLimits { Fuel = 200_000 });

        // Each growth copies 16 MiB and more.
        Assert.Equal(LimitKind.Fuel, Ends(engine, "const m = new WebAssembly.Memory({ initial: 256 }); for (let i = 0; i < 400; i++) m.grow(1)"));
    }

    [Theory]
    [InlineData("x.spin(1000000)", LimitKind.Fuel)]
    [InlineData("x.grow(2000)", LimitKind.Memory)]
    public void ARunThatEndedOnALimitReplaysToIt(string script, LimitKind kind)
    {
        // Fuel enough for the growth's copying in the second case.
        var limits = new EngineLimits { Fuel = kind == LimitKind.Fuel ? 500_000 : 100_000_000, MaxAllocatedBytes = 64 << 20 };
        ScriptEngine engine = Engine(limits);
        Assert.Equal(kind, Assert.Throws<JsLimitException>(() => Run(engine, script)).Kind);

        Assert.Null(engine.RecordLog.NotReplayableReason);
        ReplayResult replay = ScriptEngine.Replay(
            engine.RecordLog,
            new ReplayOptions { Configure = e => Configure(e, WasmExecutionMode.Auto), Limits = limits },
            TestContext.Current.CancellationToken);
        Assert.Equal(kind, replay.Limit?.Kind);
    }
}

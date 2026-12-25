using RecursiveAI.OneEcma;
using RecursiveAI.OneWasm.Text;

namespace RecursiveAI.OneWasm.JavaScript.Tests;

/// <summary><c>WebAssembly.Suspending</c> and <c>WebAssembly.promising</c>.</summary>
public class PromiseTests
{
    private const string Guest = """
        (module
          (type $ii (func (param i32) (result i32)))
          (import "m" "wait" (func $wait (type $ii)))
          (import "m" "pair" (func $pair (result i32 i64)))
          (import "m" "tag" (tag $js (param externref)))
          (import "m" "plain" (func $plain (type $ii)))
          (export "again" (func $wait))
          (memory 1)
          (table 2 funcref)
          (elem (i32.const 0) $wait $leaf)

          (func $leaf (type $ii) (local i32)
            (local.set 1 (i32.const 100))
            (i32.add (local.get 1) (call $wait (local.get 0))))
          (func $tail (type $ii) (return_call $wait (local.get 0)))

          (func (export "nested") (type $ii) (i32.add (i32.const 1000) (call $leaf (local.get 0))))
          (func (export "indirect") (type $ii)
            (i32.add (i32.const 1) (call_indirect (type $ii) (local.get 0) (i32.const 1))))
          (func (export "indirectImport") (type $ii)
            (i32.add (i32.const 1) (call_indirect (type $ii) (local.get 0) (i32.const 0))))
          (func (export "loop") (param $n i32) (result i32) (local $sum i32)
            (loop $again
              (local.set $sum (i32.add (local.get $sum) (call $wait (local.get $n))))
              (br_if $again (local.tee $n (i32.sub (local.get $n) (i32.const 1)))))
            (local.get $sum))

          (func (export "tail") (type $ii) (i32.add (i32.const 5) (call $tail (local.get 0))))
          (func (export "tailRoot") (type $ii) (return_call $wait (local.get 0)))
          (func (export "tailWasm") (type $ii) (return_call $leaf (local.get 0)))
          (func (export "tailIndirect") (type $ii) (return_call_indirect (type $ii) (local.get 0) (i32.const 0)))
          (func (export "tailCaught") (type $ii)
            (block $caught (result externref)
              (try_table (result i32) (catch $js $caught) (call $tail (local.get 0)))
              (return))
            (drop)
            (i32.const -1))

          ;; Caught after a pause, then held over a second pause and thrown again.
          (func (export "throwRef") (type $ii) (local $e exnref)
            (block $caught (result exnref)
              (try_table (result i32) (catch_all_ref $caught) (call $leaf (local.get 0)))
              (return))
            (local.set $e)
            (drop (call $wait (i32.const 0)))
            (throw_ref (local.get $e)))
          (func (export "rethrow") (type $ii)
            try (result i32)
              local.get 0
              call $wait
            catch $js
              drop
              i32.const 0
              call $wait
              drop
              rethrow 0
            end)

          (func (export "several") (result i32 i64) (call $pair))
          (func (export "grown") (type $ii)
            (i32.store (i32.const 0) (local.get 0))
            (drop (call $wait (local.get 0)))
            (drop (memory.grow (i32.const 1)))
            (i32.store (i32.const 65536) (call $wait (local.get 0)))
            (i32.add (i32.load (i32.const 0)) (i32.load (i32.const 65536))))

          (func $down (export "down") (param $n i32) (param $then i32) (result i32)
            (if (result i32) (local.get $n)
              (then (call $down (i32.sub (local.get $n) (i32.const 1)) (local.get $then)))
              (else
                (if (result i32) (local.get $then)
                  (then
                    (drop (call $wait (i32.const 0)))
                    (call $down (local.get $then) (i32.const 0)))
                  (else (i32.const 7))))))

          (func (export "plain") (type $ii) (i32.add (i32.const 1) (call $plain (local.get 0))))
          (func (export "bare") (type $ii) (call $wait (local.get 0))))
        """;

    private const string Setup = """
        const waits = [], log = [];
        const wait = x => new Promise((resolve, reject) => waits.push({ x, resolve, reject }));
        let plain = x => x;
        const tag = WebAssembly.JSTag;
        const x = new WebAssembly.Instance(new WebAssembly.Module(guest), { m: {
          wait: new WebAssembly.Suspending(wait),
          pair: new WebAssembly.Suspending(() => Promise.resolve([3, 4n])),
          plain: a => plain(a),
          tag,
        } }).exports;
        const run = (name, ...args) => WebAssembly.promising(x[name])(...args)
          .then(v => log.push(`${name}:${v}`), e => log.push(`${name}!${e instanceof Error ? e.name : e}`));
        const settle = (i, value) => { const [w] = waits.splice(i, 1); w.resolve(value ?? w.x); };
        const fail = (i, reason) => waits.splice(i, 1)[0].reject(reason);
        const all = () => log.join(' ');
        """;

    private static void Configure(ScriptEngine engine, WasmExecutionMode mode, WasmLimits? limits)
    {
        WasmJavaScript.Install(
            engine.MainRealm,
            new WasmJavaScriptOptions { ExecutionMode = mode, Limits = limits ?? WasmLimits.Default, PromiseIntegration = true });
    }

    private static ScriptEngine Engine(WasmExecutionMode mode = WasmExecutionMode.Auto, WasmLimits? limits = null)
    {
        var engine = new ScriptEngine(new ScriptEngineOptions { Configure = e => Configure(e, mode, limits) });
        Run(engine, $"var guest = new Uint8Array([{string.Join(',', WasmText.ToBinary(Guest))}]);");
        Run(engine, Setup);
        return engine;
    }

    private static string Run(ScriptEngine engine, string script) =>
        engine.ToDisplayString(engine.Evaluate(script, cancellationToken: TestContext.Current.CancellationToken));

    // Settles the waits one at a time, the newest or the oldest first, until none is left.
    private static void Drain(ScriptEngine engine, bool newestFirst)
    {
        while (Run(engine, "waits.length") != "0")
        {
            Run(engine, newestFirst ? "settle(waits.length - 1)" : "settle(0)");
        }
    }

    [Theory]
    [InlineData(WasmExecutionMode.InterpreterOnly, false)]
    [InlineData(WasmExecutionMode.InterpreterOnly, true)]
    [InlineData(WasmExecutionMode.Eager, false)]
    [InlineData(WasmExecutionMode.Eager, true)]
    public void CallsPauseAndGoOnInAnyOrder(WasmExecutionMode mode, bool newestFirst)
    {
        ScriptEngine engine = Engine(mode);
        Run(engine, """
            run('nested', 1); run('indirect', 2); run('indirectImport', 3); run('loop', 3); run('tail', 4);
            run('tailRoot', 5); run('tailWasm', 6); run('tailIndirect', 7); run('tailCaught', 8);
            run('several'); run('grown', 9); run('bare', 10); run('again', 11);
            """);
        Drain(engine, newestFirst);

        string[] results = Run(engine, "all()").Split(' ');
        Array.Sort(results, StringComparer.Ordinal);
        Assert.Equal(
            "again:11 bare:10 grown:18 indirect:103 indirectImport:4 loop:6 nested:1101 several:3,4 tail:9 tailCaught:8 "
            + "tailIndirect:7 tailRoot:5 tailWasm:106",
            string.Join(' ', results));
    }

    [Fact]
    public void ARejectionIsAnExceptionWhereTheCallPaused()
    {
        ScriptEngine engine = Engine();

        // Each script's reactions run when it ends, so what waits next is there for the next one.
        foreach (string script in (string[])
        [
            "run('nested', 1); fail(0, 'no'); run('tailCaught', 2); fail(0, 'no'); run('tailRoot', 3); fail(0, 'late')",
            "run('throwRef', 4); fail(0, 'first')", "settle(0)",
            "run('rethrow', 5); fail(0, 'second')", "settle(0)",
            "run('throwRef', 6); run('rethrow', 7)", "fail(1, 'b')", "fail(0, 'a')", "settle(1)", "settle(0)",
        ])
        {
            Run(engine, script);
        }

        Assert.Equal("nested!no tailCaught:-1 tailRoot!late throwRef!first rethrow!second throwRef!a rethrow!b", Run(engine, "all()"));
    }

    [Theory]
    [InlineData(WasmExecutionMode.InterpreterOnly)]
    [InlineData(WasmExecutionMode.Eager)]
    public void OnlyWebAssemblyMayStandBetween(WasmExecutionMode mode)
    {
        ScriptEngine engine = Engine(mode);

        Assert.Equal("SuspendError,0", Run(engine, "try { x.nested(1) } catch (e) { [e.name, waits.length].join() }"));
        Assert.Equal("SuspendError,0", Run(engine, "try { x.again(1) } catch (e) { [e.name, waits.length].join() }"));

        // Script between the promising function and the suspending one.
        Run(engine, "plain = a => x.nested(a); run('plain', 1)");
        Assert.Equal("plain!SuspendError", Run(engine, "all()"));

        // A call the script makes meanwhile is an ordinary one, and a promising one may pause.
        Run(engine, """
            log.length = 0;
            plain = a => { run('nested', a); try { x.bare(a) } catch (e) { log.push(e.name) } return x.down(3, 0) };
            run('plain', 2);
            settle(0);
            """);
        Assert.Equal("SuspendError plain:8 nested:1102", Run(engine, "all()"));
        Assert.Equal("true", Run(engine, "WebAssembly.SuspendError.prototype instanceof Error"));
    }

    [Fact]
    public void TheCallDepthCountsWhatWasPaused()
    {
        ScriptEngine engine = Engine(limits: new WasmLimits { MaxCallDepth = 100 });
        Run(engine, "run('down', 60, 30); settle(0); run('down', 60, 60); settle(0)");

        Assert.Equal("down:7 down!RangeError", Run(engine, "all()"));
        Assert.Equal("7", Run(engine, "x.down(90, 0)"));
    }

    [Fact]
    public void PausedCallsAreChargedUntilTheyEndOrAreDropped()
    {
        ScriptEngine engine = Engine(limits: new WasmLimits { MaxStoreBytes = 1 << 20 });

        // Far more in all than the limit holds at once.
        Run(engine, "for (let i = 0; i < 3000; i++) { run('nested', i); }");
        int held = int.Parse(Run(engine, "waits.length"), System.Globalization.CultureInfo.InvariantCulture);
        Assert.InRange(Run(engine, "log.filter(s => s === 'nested!RangeError').length"), "2000", "3000");
        Assert.InRange(held, 1, 3000);
        Run(engine, "log.length = 0; for (let i = 0; i < 3000; i++) { if (waits.length) settle(0); }");
        Run(engine, "log.length = 0; (async () => { for (let i = 0; i < 3000; i++) { const p = run('nested', i); settle(0); await p; } })()");
        Assert.Equal("3000", Run(engine, "log.length"));
        Assert.Equal("0", Run(engine, "log.filter(s => s.includes('!')).length"));

        // What never settles and nothing reaches gives its charge back.
        Run(engine, "for (let i = 0; i < 3000; i++) { run('nested', i); } waits.length = 0;");

        // The store would collect by itself at the next call, but at most once a second while nothing new is made.
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Run(engine, "log.length = 0; run('nested', 1)");
        Run(engine, "settle(0)");
        Assert.Equal("nested:1101", Run(engine, "all()"));
    }

    [Fact]
    public void TheWorkBudgetHoldsAcrossPauses()
    {
        ScriptEngine engine = Engine(limits: new WasmLimits { MaxWork = 2_000 });

        Assert.Throws<OperationCanceledException>(() => Run(
            engine, "plain = null; run('loop', 1000000); (async () => { for (;;) { settle(0); await 0; await 0; await 0; } })()"));
    }

    // A thousand frames without a value slot, the second time each holding a caught exception as well.
    [Theory]
    [InlineData("frames", 1)]
    [InlineData("kept", 2)]
    public void APauseCostsWorkForEachFrameAndKeptException(string export, int perFrame)
    {
        const int Depth = 1000;
        var store = new WasmStore();
        WasmFunction host = store.CreateFunction(new WasmFunctionType([], []), (caller, _, _) => caller.Store.Suspend(store));
        host.Suspends = true;
        var imports = new WasmImports();
        imports.Add("m", "f", host);
        WasmFunction run = store.Instantiate(
            WasmModule.Compile(WasmText.ToBinary("""
                (module
                  (import "m" "f" (func $f))
                  (tag $t)
                  (global $n (mut i32) (i32.const 1000))
                  (func $frames (export "frames")
                    (if (global.get $n)
                      (then (global.set $n (i32.sub (global.get $n) (i32.const 1))) (call $frames))
                      (else (call $f) (call $f))))
                  (func $kept (export "kept")
                    try
                      throw $t
                    catch $t
                      (if (global.get $n)
                        (then (global.set $n (i32.sub (global.get $n) (i32.const 1))) (call $kept))
                        (else (call $f) (call $f)))
                      rethrow 0
                    end))
                """)),
            imports).GetFunction(export);

        WasmStore.PausedCall first = store.Invoke(run, [], [], suspendable: true)!;
        long before = store.RemainingWork;
        Assert.NotNull(store.Resume(first, [], null, []));

        // Put back and taken off again, with next to nothing run between.
        Assert.InRange(before - store.RemainingWork, 2L * perFrame * Depth, (2L * perFrame * Depth) + 100);
    }

    [Fact]
    public void ASuspendingObjectDoesNothingInARealmWithoutTheFeature()
    {
        var engine = new ScriptEngine(new ScriptEngineOptions { Configure = e => WasmJavaScript.Install(e.MainRealm) });
        JsRealm other = engine.CreateRealm();
        WasmJavaScript.Install(other, new WasmJavaScriptOptions { PromiseIntegration = true });
        engine.MainRealm.DefineData(
            engine.MainRealm.Global, "marked", other.Evaluate("new WebAssembly.Suspending(() => 1)", cancellationToken: TestContext.Current.CancellationToken));
        byte[] guest = WasmText.ToBinary("""(module (import "m" "f" (func)))""");

        Assert.Equal("LinkError", Run(engine, $$"""
            try {
              new WebAssembly.Instance(new WebAssembly.Module(new Uint8Array([{{string.Join(',', guest)}}])), { m: { f: marked } });
            } catch (e) { e.name }
            """));
    }

    [Fact]
    public void TheFeatureIsOffUntilTheHostAsks()
    {
        var engine = new ScriptEngine(new ScriptEngineOptions { Configure = e => WasmJavaScript.Install(e.MainRealm) });

        Assert.Equal(
            "undefined,undefined,undefined",
            Run(engine, "[typeof WebAssembly.Suspending, typeof WebAssembly.promising, typeof WebAssembly.SuspendError].join()"));
    }

    [Fact]
    public void TimeSpentPausedIsNotCounted()
    {
        ScriptEngine engine = Engine(limits: new WasmLimits { MaxExecutionTime = TimeSpan.FromSeconds(2) });
        Run(engine, "run('loop', 2)");

        // Each longer than the limit, which the first part set for itself alone. The limit is far beyond what the
        // parts themselves need, on a slow machine too.
        Thread.Sleep(2100);
        Run(engine, "settle(0)");
        Thread.Sleep(2100);
        Run(engine, "settle(0)");

        Assert.Equal("loop:3", Run(engine, "all()"));
    }

    [Fact]
    public void ATerminatedStoreDoesNotGoOnAndACallIsResumedOnce()
    {
        var store = new WasmStore();
        object awaited = new();
        WasmFunction host = store.CreateFunction(new WasmFunctionType([], []), (caller, _, _) => caller.Store.Suspend(awaited));
        host.Suspends = true;
        var values = new WasmImports();
        values.Add("m", "f", host);
        WasmFunction run = store.Instantiate(
            WasmModule.Compile(WasmText.ToBinary("""(module (import "m" "f" (func)) (func (export "run") (call 0) (call 0)))""")),
            values).GetFunction("run");

        WasmStore.PausedCall first = store.Invoke(run, [], [], suspendable: true)!;
        Assert.Same(awaited, first.Awaited);
        WasmStore.PausedCall second = store.Resume(first, [], null, [])!;
        Assert.Throws<InvalidOperationException>(() => store.Resume(first, [], null, []));
        store.Terminate();
        WasmLimitException stopped = Assert.Throws<WasmLimitException>(() => store.Resume(second, [], null, []));
        Assert.Equal(WasmLimitKind.Terminated, stopped.Kind);
    }

    [Fact]
    public void ARunReplays()
    {
        ScriptEngine engine = Engine();
        Run(engine, "run('nested', 1); run('loop', 3); run('throwRef', 2)");
        Run(engine, "settle(1)");
        Run(engine, "fail(1, 'no')");
        Run(engine, "settle(0)");
        Drain(engine, newestFirst: true);
        string recorded = Run(engine, "all()");

        Assert.Equal("nested:1101 throwRef!no loop:6", recorded);
        Assert.Null(engine.RecordLog.NotReplayableReason);
        ReplayResult replay = ScriptEngine.Replay(
            engine.RecordLog,
            new ReplayOptions { Configure = e => Configure(e, WasmExecutionMode.Auto, null) },
            TestContext.Current.CancellationToken);
        Assert.Null(replay.Exception);
        Assert.Null(replay.Limit);
        Assert.Equal(recorded, replay.Value.AsString);
    }
}

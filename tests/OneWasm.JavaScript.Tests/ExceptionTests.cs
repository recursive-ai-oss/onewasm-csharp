using RecursiveAI.OneEcma;
using RecursiveAI.OneWasm.Text;

namespace RecursiveAI.OneWasm.JavaScript.Tests;

// Exceptions crossing between script and WebAssembly, and stops passing through every handler.
public class ExceptionTests
{
    private const string Guest = """
        (module
          (import "env" "js" (tag $js (param externref)))
          (import "env" "f" (func $f))
          (tag $t (export "t") (param i32))
          (func (export "through") call $f)
          (func (export "rethrow") try call $f catch_all rethrow 0 end)
          (func (export "value") (result externref)
            (try (result externref) (do call $f ref.null extern) (catch $js)))
          (func (export "arg") (result i32) (try (result i32) (do call $f i32.const -1) (catch $t)))
          (func (export "all") (result i32) (try (result i32) (do call $f i32.const 0) (catch_all i32.const 1)))
          (func (export "kept")
            (block $h (result exnref) (try_table (catch_all_ref $h) call $f) return)
            throw_ref)
          (func (export "raise") (param i32) local.get 0 throw $t)
          (func (export "raiseValue") (param externref) local.get 0 throw $js)
          (func (export "forever") (loop $again (try (do call $f) (catch_all)) br $again)))
        """;

    private static void Configure(ScriptEngine engine)
    {
        WasmJavaScript.Install(engine.MainRealm);
    }

    // As script, so that a replay needs no host function for it.
    private static string Bytes(string module) => $"new Uint8Array([{string.Join(',', WasmText.ToBinary(module))}])";

    private static ScriptEngine Engine(EngineLimits? limits = null)
    {
        var engine = new ScriptEngine(new ScriptEngineOptions { Configure = Configure, Limits = limits ?? new EngineLimits() });
        Run(engine, $"var guest = {Bytes(Guest)};");
        Run(engine, """
            var f = () => {};
            var x = new WebAssembly.Instance(new WebAssembly.Module(guest),
              { env: { js: WebAssembly.JSTag, f: () => f() } }).exports;
            var caught = g => { try { g(); } catch (e) { return e; } return 'nothing'; };
            """);
        return engine;
    }

    private static string Run(ScriptEngine engine, string script) =>
        engine.ToDisplayString(engine.Evaluate(script, cancellationToken: TestContext.Current.CancellationToken));

    [Fact]
    public void WhatScriptThrowsKeepsItsIdentityThroughEveryHandler() => Assert.Equal(
        "", Run(Engine(), """
            const failed = [];
            for (const v of [{}, new Error('e'), 'text', 0, null, undefined, Symbol('s'), 1n, NaN]) {
              f = () => { throw v; };
              for (const name of ['through', 'rethrow', 'kept']) {
                if (!Object.is(caught(x[name]), v)) failed.push(`${name} ${String(v)}`);
              }
              if (!Object.is(x.value(), v)) failed.push(`value ${String(v)}`);
              if (x.all() !== 1) failed.push(`all ${String(v)}`);
              if (!Object.is(caught(() => x.raiseValue(v)), v)) failed.push(`raiseValue ${String(v)}`);
            }
            failed.join()
            """));

    [Fact]
    public void ExceptionObjectsAreTheExceptionsOfWebAssembly() => Assert.Equal(
        "true,true,7,5,true,true,true,true,1,-1", Run(Engine(), """
            const raised = caught(() => x.raise(7));
            const made = new WebAssembly.Exception(x.t, [5], { traceStack: true });
            f = () => { throw made; };
            const results = [raised instanceof WebAssembly.Exception, raised.is(x.t), raised.getArg(x.t, 0),
              x.arg(), caught(x.through) === made, caught(x.kept) === made, typeof made.stack === 'string'];
            f = () => { throw raised; };
            results.push(caught(x.rethrow) === raised);
            results.push(x.all());
            // Another tag of the same type does not match.
            f = () => { throw new WebAssembly.Exception(new WebAssembly.Tag({ parameters: ['i32'] }), [3]); };
            results.push(caught(x.arg) instanceof WebAssembly.Exception ? -1 : 0);
            results.join()
            """));

    [Fact]
    public void IdentityHoldsThroughNestedCalls() => Assert.Equal(
        "true,true,9", Run(Engine(), """
            const error = {};
            let depth = 0;
            const nest = last => () => {
              if (++depth === 4) last();
              x[['through', 'rethrow', 'kept'][depth % 3]]();
            };
            f = nest(() => { throw error; });
            const first = caught(x.through) === error;
            depth = 0;
            f = nest(() => x.raise(9));
            const second = caught(x.rethrow);
            depth = 0;
            [first, second.is(x.t), second.getArg(x.t, 0)].join()
            """));

    [Fact]
    public void TheStartFunctionThrowsWhatScriptThrew()
    {
        ScriptEngine engine = Engine();
        Run(engine, $"var starting = {Bytes("(module (import \"env\" \"f\" (func $f)) (start $f))")};");

        Assert.Equal("true", Run(engine, """
            const error = {};
            const m = new WebAssembly.Module(starting);
            caught(() => new WebAssembly.Instance(m, { env: { f() { throw error; } } })) === error
            """));
    }

    [Fact]
    public void ARunThatUsesTagsAndExceptionsReplays()
    {
        ScriptEngine engine = Engine();
        Assert.Equal("true,true,true,3", Run(engine, """
            const error = {};
            f = () => { throw error; };
            const results = [caught(x.through) === error, x.value() === error];
            const raised = caught(() => x.raise(3));
            results.push(WebAssembly.JSTag === WebAssembly.JSTag, raised.getArg(x.t, 0));
            results.join()
            """));
        Assert.Null(engine.RecordLog.NotReplayableReason);

        ReplayResult replay = ScriptEngine.Replay(
            engine.RecordLog,
            new ReplayOptions { Configure = Configure },
            TestContext.Current.CancellationToken);
        Assert.Null(replay.Exception);
        Assert.Equal("true,true,true,3", replay.Value.AsString);
    }

    [Theory]
    [InlineData("f = () => {};")]
    [InlineData("f = () => { throw 1; };")]
    [InlineData("f = () => { x.raise(1); };")]
    [InlineData("f = () => { for (;;) {} };")]
    public void ALoopThatCatchesEverythingIsStoppedByTheHost(string setUp)
    {
        ScriptEngine engine = Engine();
        Run(engine, setUp);
        using var watchdog = new Timer(_ => engine.Interrupt(), null, 200, Timeout.Infinite);

        Assert.Throws<JsLimitException>(() => Run(engine, "try { x.forever(); } catch (e) { globalThis.saw = true; }"));

        Assert.Equal("undefined", Run(engine, "typeof globalThis.saw"));
    }

    [Fact]
    public void ALoopThatCatchesEverythingIsStoppedByTheWallClock()
    {
        // Without a limit of its own the engine counts the time from its creation, setup included: a budget
        // opened afterwards times the loop alone.
        var limits = new EngineLimits();
        ScriptEngine engine = Engine(limits);
        Run(engine, "f = () => { throw 1; };");
        limits.WallClockMs = 500;

        Assert.Throws<JsLimitException>(() => engine.RunWithBudget(() => Run(engine, "x.forever()")));
    }
}

using RecursiveAI.OneEcma;
using RecursiveAI.OneEcma.Diagnostics;

namespace RecursiveAI.OneWasm.JavaScript.Tests;

/// <summary>
/// Scripts that start compiles and are then stopped, again and again. Where the stop falls depends on
/// timing, so a run's recording may or may not be replayable; a recording that does not say it cannot be replayed
/// has to replay.
/// </summary>
public sealed class CompileReplayTests
{
    [Fact]
    public void RepeatedInterruptsOfScriptsThatStartCompilesReplayOrSayThatTheyCannot()
    {
        var limits = new WasmLimits { MaxModuleSize = 1 << 20 };
        void Configure(ScriptEngine e) => WasmJavaScript.Install(e.MainRealm, new WasmJavaScriptOptions { Limits = limits });
        CancellationToken test = TestContext.Current.CancellationToken;
        for (int run = 0; run < 8; run++)
        {
            var engine = new ScriptEngine(new ScriptEngineOptions { Configure = Configure });

            // A module of one large custom section, so that its compile ends at about the time of the interrupt.
            engine.Evaluate("var b = new Uint8Array(300000); b.set([0,97,115,109,1,0,0,0,0,0xd4,0xa7,0x12]); var f = 0;", cancellationToken: test);
            for (int i = 0; i < 20; i++)
            {
                // A thread of its own: a busy thread pool would deliver a timer late.
                var interrupter = new Thread(() =>
                {
                    Thread.Sleep(20);
                    engine.Interrupt();
                });
                interrupter.Start();
                Assert.Throws<JsLimitException>(() => engine.Evaluate(
                    "for (let i = 0; i < 4; i++) WebAssembly.compile(b).then(() => f++, () => f++); for (;;) {}", cancellationToken: test));
                interrupter.Join();
            }

            engine.ClearInterrupt();
            engine.Idle();
            AssertReplaysOrSaysThatItCannot(engine, Configure);
        }
    }

    [Fact]
    public void RunsThatTheWallClockEndsWhileTheyCompileReplayOrSayThatTheyCannot()
    {
        // Room for only a few modules to wait, so that most compiles are refused and done at once.
        var limits = new WasmLimits { MaxModuleSize = 1 << 20 };
        void Configure(ScriptEngine e) => WasmJavaScript.Install(e.MainRealm, new WasmJavaScriptOptions { Limits = limits });
        CancellationToken test = TestContext.Current.CancellationToken;
        for (int run = 0; run < 8; run++)
        {
            var engineLimits = new EngineLimits();
            var engine = new ScriptEngine(new ScriptEngineOptions { Configure = Configure, Limits = engineLimits });
            engine.Evaluate("var b = new Uint8Array(300000); b.set([0,97,115,109,1,0,0,0,0,0xd4,0xa7,0x12]); var f = 0;", cancellationToken: test);
            for (int i = 0; i < 5; i++)
            {
                // The script does little but compile, so the deadline mostly passes inside a call of compile.
                engineLimits.WallClockMs = 5 + (3 * i);
                JsLimitException stopped = Assert.Throws<JsLimitException>(() => engine.RunWithBudget(() => engine.Evaluate(
                    "for (;;) WebAssembly.compile(b).then(() => f++, () => f++);", cancellationToken: test)));
                Assert.Equal(LimitKind.WallClock, stopped.Kind);
                engineLimits.WallClockMs = 0;
            }

            Drain(engine);
            AssertReplaysOrSaysThatItCannot(engine, Configure);
        }
    }

    // The deadline can pass between a call of compile and its then, which leaves a rejection nobody handles.
    // The event loop throws each of those, so it runs until it has none left.
    private static void Drain(ScriptEngine engine)
    {
        while (true)
        {
            try
            {
                engine.Idle();
                return;
            }
            catch (JsException)
            {
            }
        }
    }

    private static void AssertReplaysOrSaysThatItCannot(ScriptEngine engine, Action<ScriptEngine> configure)
    {
        CancellationToken test = TestContext.Current.CancellationToken;
        string settled = engine.ToDisplayString(engine.Evaluate("f", cancellationToken: test));
        if (engine.RecordLog.NotReplayableReason is { } reason)
        {
            Assert.NotEmpty(reason);
            return;
        }

        ReplayResult replay = ScriptEngine.Replay(engine.RecordLog, new ReplayOptions { Configure = configure, Trace = false }, test);
        Assert.Null(replay.Divergence);
        Assert.Equal(settled, engine.ToDisplayString(replay.Value));
    }
}

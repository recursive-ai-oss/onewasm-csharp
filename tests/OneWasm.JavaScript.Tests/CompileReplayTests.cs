using RecursiveAI.OneEcma;
using RecursiveAI.OneEcma.Diagnostics;

namespace RecursiveAI.OneWasm.JavaScript.Tests;

/// <summary>
/// Scripts that start compiles and are then interrupted, again and again. Where the interrupt falls depends on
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
            string settled = engine.ToDisplayString(engine.Evaluate("f", cancellationToken: test));

            if (engine.RecordLog.NotReplayableReason is { } reason)
            {
                Assert.NotEmpty(reason);
                continue;
            }

            ReplayResult replay = ScriptEngine.Replay(engine.RecordLog, new ReplayOptions { Configure = Configure, Trace = false }, test);
            Assert.Null(replay.Divergence);
            Assert.Equal(settled, engine.ToDisplayString(replay.Value));
        }
    }
}

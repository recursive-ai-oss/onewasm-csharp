using System.Diagnostics;
using RecursiveAI.OneEcma;
using RecursiveAI.OneEcma.Diagnostics;
using RecursiveAI.OneWasm.Text;
using RecursiveAI.OneWasm.Validation;

namespace RecursiveAI.OneWasm.JavaScript.Tests;

/// <summary>
/// Every way OneEcma stops a run (<c>Terminate</c>, <c>Interrupt</c>, the wall clock, a cancellation) ends running
/// code, and a recording of the run replays. Only <c>Terminate</c> ends background compiles: after the others the
/// engine runs on, and their promises settle.
/// </summary>
public sealed class StopTests
{
    public enum Way
    {
        Interrupt,
        Terminate,
        WallClock,
        Cancel,
    }

    // Far longer than any stop should take, and short enough to tell from a wait without an end.
    private static readonly TimeSpan Promptly = TimeSpan.FromSeconds(10);

    private static CancellationToken Test => TestContext.Current.CancellationToken;

    // A body whose response is the text "never" sends the header and then nothing.
    private sealed class Never : IWasmStreamingBody
    {
        public WasmStreamingSink? Sink;
        public int Cancels;

        public void Read(WasmStreamingSink sink)
        {
            Sink = sink;
            sink.Write([0, 97, 115, 109, 1, 0, 0, 0]);
        }

        public void Cancel() => Cancels++;
    }

    // Keeps the tasks of the engine's background compiles, to see them end.
    private sealed class Page
    {
        public readonly List<Task<object>> Compiles = [];
        public readonly EngineLimits Limits = new();
        public readonly Never Body = new();

        // Set to keep a finished compile from the engine until it is completed.
        public TaskCompletionSource? Hold;
        public readonly ScriptEngine Engine;

        public Page()
        {
            Engine = new ScriptEngine(new ScriptEngineOptions { Configure = Configure, Limits = Limits });
        }

        private void Configure(ScriptEngine engine) => WasmJavaScript.Install(engine.MainRealm, new WasmJavaScriptOptions
        {
            StreamingSource = (_, _) => Body,
            TaskBridge = (realm, start, complete) =>
            {
                Task<object> task = start();
                if (Hold is { } hold)
                {
                    task = After(hold.Task, task);
                }

                Compiles.Add(task);
                return JsMarshal.FromTask(realm, "compile", () => task, (_, result) => complete(result));
            },
        });

        public void Run(string script) => Engine.Evaluate(script, cancellationToken: Test);

        public string Text(string script) => Engine.ToDisplayString(Engine.Evaluate(script, cancellationToken: Test));

        public void Bytes(string name, byte[] bytes) => Engine.MainRealm.DefineData(
            Engine.MainRealm.Global, name, JsValue.FromObject(Engine.MainRealm.NewArrayBuffer(bytes)));
    }

    private static async Task<object> After(Task first, Task<object> then)
    {
        await first;
        return await then;
    }

    // Millions of values to check in a few thousand bytes, or with more calls, billions.
    private static byte[] Slow(int calls)
    {
        string values = string.Concat(Enumerable.Repeat(" i32", 1000));
        string body = string.Concat(Enumerable.Repeat("call $make call $take ", calls));
        return WasmText.ToBinary($"(module (func $make (result{values}) unreachable) (func $take (param{values})) (func {body}))");
    }

    private const string Watch = "var ran = ''; const watch = p => p.then(() => { ran += 'f'; }, () => { ran += 'r'; }); 0";

    // 64 compiles of which only a few can be under way, and a streamed one whose end never comes.
    private const string StartAll =
        "for (let i = 0; i < 64; i++) watch(WebAssembly.compile(big)); watch(WebAssembly.compileStreaming('never')); 0";

    // Does something that stops the engine while it pumps, and says how long until every compile had ended.
    private static TimeSpan Ends(Page page, Stopwatch since)
    {
        Assert.True(Task.WaitAll(page.Compiles.ToArray<Task>(), (int)Promptly.TotalMilliseconds, Test), "a compile went on after the stop");
        return since.Elapsed;
    }

    private static void Report(string what, TimeSpan took) =>
        TestContext.Current.TestOutputHelper?.WriteLine($"{what}: {took.TotalMilliseconds:F0} ms");

    private static void AssertEndedByStop(Page page)
    {
        // Some may have been compiled before the stop; the queue behind them must not have been.
        int modules = page.Compiles.Count(task => task.Result is WasmModule);
        Assert.True(modules < 32, $"{modules} of 64 compiles ran to their end");
        Assert.False(page.Compiles[^1].Result is WasmModule);
    }

    [Fact]
    public void TerminateWhileTheEngineIsIdleEndsItsCompiles()
    {
        var page = new Page();
        page.Run(Watch);
        page.Bytes("big", Slow(100_000));
        page.Run(StartAll);

        var since = Stopwatch.StartNew();
        page.Engine.Terminate();
        Report("Terminate while idle", Ends(page, since));
        AssertEndedByStop(page);

        // What the stream still brings is refused, and the body cancelled.
        page.Body.Sink!.Write([0]);
        page.Body.Sink.Write([0]);
        Assert.Equal(1, page.Body.Cancels);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TerminateEndsTheWaitForCompiles(bool async)
    {
        var page = new Page();
        page.Run(Watch);
        page.Bytes("big", Slow(100_000));
        var since = Stopwatch.StartNew();

        async Task Pump()
        {
            page.Run(StartAll);
            since.Restart();
            using var timer = new Timer(_ => page.Engine.Terminate(), null, 100, Timeout.Infinite);
            if (async)
            {
                await page.Engine.RunUntilIdleAsync(Test);
            }
            else
            {
                page.Engine.RunUntilIdle(Test);
            }
        }

        // Not on the test's own thread, so that a wait without an end fails the test.
        JsLimitException thrown = await Assert.ThrowsAsync<JsLimitException>(() => Task.Run(Pump, Test).WaitAsync(Promptly, Test));
        Assert.Equal(LimitKind.Terminated, thrown.Kind);
        Report($"Terminate while {(async ? "awaiting" : "waiting")}", since.Elapsed);
        // The stalled stream ends at its next write.
        page.Body.Sink!.Write([0]);
        Ends(page, since);
        AssertEndedByStop(page);
    }

    // Nothing runs for a stream whose bytes have stopped coming, so it does not hear of Terminate by itself.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AStalledStreamOfATerminatedEngineEndsAtItsNextWriteOrByCompileCancellation(bool cancelled)
    {
        using var gone = new CancellationTokenSource();
        var body = new Never();
        var compiles = new List<Task<object>>();
        var engine = new ScriptEngine();
        WasmJavaScript.Install(engine.MainRealm, new WasmJavaScriptOptions
        {
            CompileCancellation = gone.Token,
            StreamingSource = (_, _) => body,
            TaskBridge = (realm, start, complete) =>
            {
                Task<object> task = start();
                compiles.Add(task);
                return JsMarshal.FromTask(realm, "compile", () => task, (_, result) => complete(result));
            },
        });
        engine.Evaluate("WebAssembly.compileStreaming('never'); 0", cancellationToken: Test);
        EngineCompiles queued = WasmJavaScript.CompilesOf(engine)!;

        // Its turn for the first bytes is over.
        Assert.True(SpinWait.SpinUntil(
            () => CompileScheduler.Waiting(queued.Owner) == 0 && CompileScheduler.Running(queued.Owner) == 0, Promptly));
        engine.Terminate();
        Assert.False(compiles[0].IsCompleted);
        Assert.True(queued.Bytes.Held > 0);

        if (cancelled)
        {
            gone.Cancel();
        }
        else
        {
            body.Sink!.Write([0]);
            Assert.Equal(1, body.Cancels);
        }

        await compiles[0].WaitAsync(Promptly, Test);
        Assert.Equal(0, queued.Bytes.Held);
    }

    // The compile is held back until the stop is over, so that it is pending when the stop comes; a stream is, too,
    // until its end arrives.
    [Theory]
    [InlineData(Way.Interrupt)]
    [InlineData(Way.WallClock)]
    [InlineData(Way.Cancel)]
    public void AStopOfASlowScriptLeavesCompilesToSettle(Way way)
    {
        var page = new Page { Hold = new TaskCompletionSource() };
        page.Run(Watch);
        page.Bytes("big", Slow(10));
        const string Start = "watch(WebAssembly.compile(big)); watch(WebAssembly.compileStreaming('never')); ";

        using var cancel = new CancellationTokenSource();
        using Timer? timer = way == Way.WallClock ? null : new Timer(
            _ =>
            {
                if (way == Way.Interrupt)
                {
                    page.Engine.Interrupt();
                }
                else
                {
                    cancel.Cancel();
                }
            },
            null, 100, Timeout.Infinite);
        page.Run(Start + "0");
        void Spin() => page.Engine.Evaluate("for (;;) {}", cancellationToken: cancel.Token);
        Exception thrown = Assert.ThrowsAny<Exception>(() =>
        {
            if (way == Way.WallClock)
            {
                page.Limits.WallClockMs = 100;
                page.Engine.RunWithBudget(Spin);
            }
            else
            {
                Spin();
            }
        });
        Assert.True(thrown is JsLimitException or OperationCanceledException, thrown.ToString());
        page.Limits.WallClockMs = 0;

        AssertSettlesAfterwards(page);
    }

    // A host that pumps its loop for a while and then goes to other work.
    [Theory]
    [InlineData(Way.Interrupt, false)]
    [InlineData(Way.WallClock, false)]
    [InlineData(Way.Cancel, false)]
    [InlineData(Way.Interrupt, true)]
    [InlineData(Way.Cancel, true)]
    public async Task AStoppedPumpLeavesCompilesToSettle(Way way, bool async)
    {
        var page = new Page { Hold = new TaskCompletionSource() };
        page.Run(Watch);
        page.Bytes("big", Slow(10));
        page.Run("watch(WebAssembly.compile(big)); watch(WebAssembly.compileStreaming('never')); 0");

        using var cancel = new CancellationTokenSource();
        if (way == Way.Interrupt)
        {
            page.Engine.Interrupt();
        }

        async Task Pump()
        {
            if (way == Way.Cancel)
            {
                cancel.CancelAfter(100);
            }

            if (async)
            {
                await page.Engine.RunUntilIdleAsync(cancel.Token);
            }
            else
            {
                page.Engine.RunUntilIdle(cancel.Token);
            }
        }

        Func<Task> run = Pump;
        if (way == Way.WallClock)
        {
            page.Limits.WallClockMs = 100;
            run = () => page.Engine.RunWithBudgetAsync(Pump);
        }

        // An awaiting host hears of an interrupt when something arrives for the engine: here the finished compile,
        // which stays queued.
        using var arrival = new Timer(
            _ => page.Hold.TrySetResult(), null, async && way == Way.Interrupt ? 100 : Timeout.Infinite, Timeout.Infinite);

        Exception thrown = await Assert.ThrowsAnyAsync<Exception>(() => Task.Run(run, Test).WaitAsync(Promptly, Test));
        Assert.True(thrown is JsLimitException or OperationCanceledException, thrown.ToString());
        page.Limits.WallClockMs = 0;

        AssertSettlesAfterwards(page);
    }

    // The stream takes bytes while no script runs, and both promises are fulfilled once the engine runs again.
    private static void AssertSettlesAfterwards(Page page)
    {
        Assert.Equal("", page.Text("ran"));
        page.Body.Sink!.Write([0, 2, 1, 0x61]);
        page.Body.Sink.Complete();
        page.Hold!.TrySetResult();
        page.Engine.RunUntilIdle(new CancellationTokenSource(Promptly).Token);
        Assert.Equal("ff", page.Text("ran"));
        Assert.Equal(0, page.Body.Cancels);
        Assert.Equal(0, WasmJavaScript.CompilesOf(page.Engine)!.Bytes.Held);
    }

    [Fact]
    public void ARunThatLeftCompilesPendingReplays()
    {
        static void Configure(ScriptEngine e) => WasmJavaScript.Install(e.MainRealm);
        var engine = new ScriptEngine(new ScriptEngineOptions { Configure = Configure });
        engine.Evaluate(Declare("big", Slow(100_000)) + "var done = 0; 0", cancellationToken: Test);
        using var timer = new Timer(_ => engine.Interrupt(), null, 100, Timeout.Infinite);
        Assert.Throws<JsLimitException>(() => engine.Evaluate(
            "WebAssembly.compile(big).then(() => { done++; }); for (;;) {}", cancellationToken: Test));
        engine.ClearInterrupt();
        engine.RunUntilIdle(Test);
        Assert.Equal(1, engine.Evaluate("done", cancellationToken: Test).AsNumber);

        Assert.Null(engine.RecordLog.NotReplayableReason);
        ReplayResult replay = ScriptEngine.Replay(engine.RecordLog, new ReplayOptions { Configure = Configure, Trace = false }, Test);
        Assert.Null(replay.Divergence);
        Assert.Equal(1, replay.Value.AsNumber);
    }

    [Fact]
    public async Task TwoCompilesAndAnInterruptLeaveNothingToWaitFor()
    {
        var page = new Page();
        page.Run(Watch);
        page.Bytes("big", Slow(10));
        page.Run("watch(WebAssembly.compile(big)); watch(WebAssembly.compile(big)); 0");

        await Task.Run(
            () =>
            {
                page.Engine.Interrupt();
                JsLimitException? stopped = null;
                try
                {
                    page.Engine.RunUntilIdle(Test);
                }
                catch (JsLimitException e)
                {
                    stopped = e;
                }

                TestContext.Current.TestOutputHelper?.WriteLine(
                    $"first RunUntilIdle threw: {stopped?.Kind.ToString() ?? "nothing"}; withdrawn: {page.Engine.ClearInterrupt()}");
                page.Engine.RunUntilIdle(Test);
                Assert.False(page.Engine.HasPendingHostOperations);
            },
            Test).WaitAsync(Promptly, Test);
    }

    private const string Spin = """
        (module
          (func $leaf)
          (func (export "spin") (loop $l (call $leaf) (br $l)))
          (func (export "one") (result i32) i32.const 1))
        """;

    // Declares a module's bytes in script, as a recording has to hold them. The calls that Slow repeats are written
    // by a loop, so that the source stays small.
    private static string Declare(string name, byte[] bytes)
    {
        ReadOnlySpan<byte> calls = [0x10, 0, 0x10, 1];
        int start = bytes.AsSpan().IndexOf(calls), count = 0;
        while (start >= 0 && bytes.AsSpan(start + (4 * count)).StartsWith(calls))
        {
            count++;
        }

        if (count == 0)
        {
            return $"var {name} = new Uint8Array([{string.Join(',', bytes)}]);";
        }

        return $"var {name} = new Uint8Array({bytes.Length}); {name}.set([{string.Join(',', bytes[..start])}]); "
            + $"for (let i = 0; i < {count}; i++) {name}.set([16,0,16,1], {start} + 4 * i); "
            + $"{name}.set([{string.Join(',', bytes[(start + (4 * count))..])}], {start + (4 * count)});";
    }

    // Records a run that is stopped 300 ms after it starts, replays it, and requires the same end.
    private static void Replays(Way way, string setUp, string script, bool drain)
    {
        var limits = new EngineLimits();
        static void Configure(ScriptEngine e) => WasmJavaScript.Install(e.MainRealm);
        var engine = new ScriptEngine(new ScriptEngineOptions { Configure = Configure, Limits = limits });
        engine.Evaluate(Declare("spin", WasmText.ToBinary(Spin)) + Declare("big", Slow(1_000_000)), cancellationToken: Test);
        engine.Evaluate(setUp, cancellationToken: Test);

        using var cancel = new CancellationTokenSource();
        using Timer? timer = way == Way.WallClock ? null : new Timer(
            _ =>
            {
                switch (way)
                {
                    case Way.Interrupt:
                        engine.Interrupt();
                        break;
                    case Way.Terminate:
                        engine.Terminate();
                        break;
                    default:
                        cancel.Cancel();
                        break;
                }
            },
            null, 300, Timeout.Infinite);

        void Run()
        {
            engine.Evaluate(script, cancellationToken: cancel.Token);
            if (drain)
            {
                engine.RunUntilIdle(cancel.Token);
            }
        }

        var since = Stopwatch.StartNew();
        Exception thrown = Assert.ThrowsAny<Exception>(() =>
        {
            if (way == Way.WallClock)
            {
                limits.WallClockMs = 300;
                engine.RunWithBudget(Run);
            }
            else
            {
                Run();
            }
        });
        Report($"{way} of '{script}'", since.Elapsed);
        if (way == Way.Cancel)
        {
            Assert.IsAssignableFrom<OperationCanceledException>(thrown);
        }
        else
        {
            LimitKind kind = way == Way.WallClock ? LimitKind.WallClock : LimitKind.Terminated;
            Assert.Equal(kind, Assert.IsType<JsLimitException>(thrown).Kind);
        }

        Assert.Null(engine.RecordLog.NotReplayableReason);
        limits.WallClockMs = 0;
        ReplayResult replay = ScriptEngine.Replay(engine.RecordLog, new ReplayOptions { Configure = Configure, Trace = false }, Test);
        Assert.Null(replay.Divergence);

        // A compile may still be under way.
        engine.Terminate();
        if (drain && way is Way.WallClock or Way.Cancel)
        {
            // The event loop found the stop while it waited, where no script ran and OneEcma records nothing: the
            // replay ends without the limit, having run all the script that the recording ran.
            Assert.Null(replay.Limit);
            Assert.Null(replay.Exception);
        }
        else if (way == Way.Cancel)
        {
            Assert.Equal(LimitKind.Cancelled, replay.Limit?.Kind);
        }
        else
        {
            Assert.Equal(way == Way.WallClock ? LimitKind.WallClock : LimitKind.Terminated, replay.Limit?.Kind);
        }
    }

    private const string MakeSpin = "const x = new WebAssembly.Instance(new WebAssembly.Module(spin)).exports; x.one(); 0";

    // A compile that has been asked for the engine's stop token: from then on the engine has one.
    private const string CompiledBefore = MakeSpin + "; WebAssembly.compile(spin); 0";

    [Theory]
    [InlineData(Way.Interrupt, MakeSpin)]
    [InlineData(Way.Terminate, MakeSpin)]
    [InlineData(Way.WallClock, MakeSpin)]
    [InlineData(Way.Cancel, MakeSpin)]
    [InlineData(Way.Interrupt, CompiledBefore)]
    [InlineData(Way.Terminate, CompiledBefore)]
    [InlineData(Way.WallClock, CompiledBefore)]
    [InlineData(Way.Cancel, CompiledBefore)]
    public void ARunStoppedInWebAssemblyReplays(Way way, string setUp) => Replays(way, setUp, "x.spin()", drain: false);

    [Theory]
    [InlineData(Way.Interrupt)]
    [InlineData(Way.Terminate)]
    [InlineData(Way.WallClock)]
    [InlineData(Way.Cancel)]
    public void ARunStoppedWhileScriptWaitsForACompileReplays(Way way) =>
        Replays(way, "0", "new WebAssembly.Module(big)", drain: false);

    [Theory]
    [InlineData(Way.Interrupt)]
    [InlineData(Way.Terminate)]
    [InlineData(Way.WallClock)]
    [InlineData(Way.Cancel)]
    public void ARunStoppedWhileACompileWaitsReplays(Way way) => Replays(
        way, "0", "WebAssembly.compile(big).then(() => { globalThis.done = true; }); 0", drain: true);

    // A replay does not run what a stop cut short, so it lacks what that code wrote, and OneEcma says so.
    [Fact]
    public void WebAssemblyUsedAfterAStopInItIsNotReplayable()
    {
        static void Configure(ScriptEngine e) => WasmJavaScript.Install(e.MainRealm);
        var engine = new ScriptEngine(new ScriptEngineOptions { Configure = Configure });
        engine.Evaluate(Declare("spin", WasmText.ToBinary(Spin)) + MakeSpin, cancellationToken: Test);
        using var timer = new Timer(_ => engine.Interrupt(), null, 300, Timeout.Infinite);
        Assert.Throws<JsLimitException>(() => engine.Evaluate("x.spin()", cancellationToken: Test));
        Assert.Null(engine.RecordLog.NotReplayableReason);

        Assert.Equal("1", engine.ToDisplayString(engine.Evaluate("x.one()", cancellationToken: Test)));
        Assert.NotNull(engine.RecordLog.NotReplayableReason);
    }

    // The engine's own wall clock, which counts from its creation and needs no budget.
    [Fact]
    public void ARunThatTheEnginesWallClockStoppedInWebAssemblyReplays()
    {
        var limits = new EngineLimits { WallClockMs = 3000 };
        static void Configure(ScriptEngine e) => WasmJavaScript.Install(e.MainRealm);
        var engine = new ScriptEngine(new ScriptEngineOptions { Configure = Configure, Limits = limits });
        engine.Evaluate(Declare("spin", WasmText.ToBinary(Spin)), cancellationToken: Test);
        engine.Evaluate(MakeSpin, cancellationToken: Test);
        Assert.Equal(LimitKind.WallClock, Assert.Throws<JsLimitException>(() => engine.Evaluate("x.spin()", cancellationToken: Test)).Kind);
        Assert.Null(engine.RecordLog.NotReplayableReason);
        ReplayResult replay = ScriptEngine.Replay(engine.RecordLog, new ReplayOptions { Configure = Configure, Trace = false }, Test);
        Assert.Null(replay.Divergence);
        Assert.Equal(LimitKind.WallClock, replay.Limit?.Kind);
    }
}

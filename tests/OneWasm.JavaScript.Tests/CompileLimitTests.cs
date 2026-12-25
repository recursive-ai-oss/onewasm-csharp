using System.Diagnostics;
using System.Runtime.CompilerServices;
using RecursiveAI.OneEcma;
using RecursiveAI.OneWasm.Text;
using RecursiveAI.OneWasm.Validation;

namespace RecursiveAI.OneWasm.JavaScript.Tests;

/// <summary>Background compiles share a few threads, take turns by engine, hold bounded bytes and end with their engine.</summary>
public sealed class CompileLimitTests
{
    private static CancellationToken Test => TestContext.Current.CancellationToken;

    // Each call checks a thousand values: a small module that takes long to validate.
    private static byte[] Slow(int calls)
    {
        string values = string.Concat(Enumerable.Repeat(" i32", 1000));
        string body = string.Concat(Enumerable.Repeat("call $make call $take ", calls));
        return WasmText.ToBinary($"(module (func $make (result{values}) unreachable) (func $take (param{values})) (func {body}))");
    }

    private static ScriptEngine Engine(byte[] module, CancellationTokenSource? page = null)
    {
        var engine = new ScriptEngine();
        WasmJavaScript.Install(engine.MainRealm, new WasmJavaScriptOptions
        {
            CompileCancellation = page?.Token ?? default,
        });
        engine.Evaluate(
            $"var done = 0, failed = ''; const bytes = new Uint8Array([{string.Join(',', module)}]);" +
            "const compile = n => { for (let i = 0; i < n; i++) WebAssembly.compile(bytes).then(() => done++, e => failed += e.name + ';'); };",
            cancellationToken: Test);
        return engine;
    }

    private static void Run(ScriptEngine engine, string script) => engine.Evaluate(script + "; 0", cancellationToken: Test);

    private static string Read(ScriptEngine engine, string script) =>
        engine.ToDisplayString(engine.Evaluate(script, cancellationToken: Test));

    private static void Until(Func<bool> condition)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(60), "Timed out.");
            Thread.Sleep(5);
        }
    }

    [Fact]
    public void AnotherEnginesSmallCompileDoesNotWaitForTheQueue()
    {
        ScriptEngine busy = Engine(Slow(20_000));
        Run(busy, "compile(32)");
        EngineCompiles queued = WasmJavaScript.CompilesOf(busy)!;
        Assert.InRange(CompileScheduler.Workers, 1, CompileScheduler.Limit + 1);

        ScriptEngine other = Engine([0, 97, 115, 109, 1, 0, 0, 0]);
        Run(other, "compile(1)");
        other.Idle();
        Assert.Equal("1", Read(other, "done"));

        // The first engine's are still nearly all to do.
        Assert.True(CompileScheduler.Waiting(queued.Owner) > 16);
        Assert.InRange(CompileScheduler.Workers, 1, CompileScheduler.Limit + 1);
        busy.Terminate();
        Until(() => CompileScheduler.Waiting(queued.Owner) == 0);
    }

    [Theory]
    [InlineData("terminate")]
    [InlineData("cancel")]
    public void AStoppedEnginesCompilesLeaveTheQueue(string how)
    {
        using var cancel = new CancellationTokenSource();
        ScriptEngine engine = Engine(Slow(20_000), cancel);
        Run(engine, "compile(32)");
        EngineCompiles queued = WasmJavaScript.CompilesOf(engine)!;
        if (how == "terminate")
        {
            engine.Terminate();
        }
        else
        {
            cancel.Cancel();
            Assert.Equal(0, queued.Bytes.Held);
        }

        Until(() => CompileScheduler.Waiting(queued.Owner) == 0);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference Engine, CompileOwner Owner) Drop()
    {
        ScriptEngine engine = Engine(Slow(100_000));
        Run(engine, "compile(32)");
        return (new WeakReference(engine), WasmJavaScript.CompilesOf(engine)!.Owner);
    }

    [Fact]
    public void ADroppedEngineIsNotKeptByItsCompiles()
    {
        (WeakReference engine, CompileOwner owner) = Drop();
        Until(() =>
        {
            GC.Collect();
            return !engine.IsAlive;
        });
        Until(() => CompileScheduler.Waiting(owner) == 0);
    }

    [Theory]
    [InlineData("compile(bytes)")]
    [InlineData("instantiate(bytes)")]
    [InlineData("compileStreaming(bytes)")]
    public void WaitingBytesAreBounded(string call)
    {
        byte[] module = Slow(2_000);
        var engine = new ScriptEngine();
        WasmJavaScript.Install(engine.MainRealm, new WasmJavaScriptOptions
        {
            // Room for two of the modules.
            Limits = WasmLimits.Default with { MaxModuleSize = module.Length + 5_000 },
            StreamingSource = (realm, value) => new Body(realm.GetBytes(value.AsObject!).ToArray()),
        });
        Run(engine, $"var out = []; const bytes = new Uint8Array([{string.Join(',', module)}]);" +
            $"const go = i => WebAssembly.{call}.then(() => out[i] = 'ok', e => out[i] = e.name)");
        Run(engine, "go(0); go(1); go(2)");
        engine.Idle();
        Assert.Equal("ok,ok,CompileError", Read(engine, "out.join()"));

        // What is done holds nothing.
        Run(engine, "go(3)");
        engine.Idle();
        Assert.Equal("ok", Read(engine, "out[3]"));
        EngineCompiles queued = WasmJavaScript.CompilesOf(engine)!;
        Assert.Equal(0, queued.Bytes.Held);
    }

    private sealed class Body(byte[] bytes) : IWasmStreamingBody
    {
        public void Read(WasmStreamingSink sink)
        {
            sink.Write(bytes);
            sink.Complete();
        }

        public void Cancel()
        {
        }
    }

    [Fact]
    public void AReleasedRealmsCompilesDoNotFillTheRoom()
    {
        var engine = new ScriptEngine();
        JsRealm frame = engine.CreateRealm();
        var options = new WasmJavaScriptOptions
        {
            Limits = WasmLimits.Default with { MaxStoreBytes = 8192 },
            StreamingSource = (_, value) => new Endless(),
        };
        WasmJavaScript.Install(frame, options);
        WasmJavaScript.Install(engine.MainRealm, options);
        frame.Evaluate("WebAssembly.compileStreaming(1); WebAssembly.compileStreaming(2); 0", cancellationToken: Test);
        engine.RunJobs(Test);
        engine.ReleaseRealm(frame);

        engine.Evaluate(
            "var out; WebAssembly.compile(new Uint8Array([0,97,115,109,1,0,0,0])).then(() => out = 'ok', e => out = e.name); 0",
            cancellationToken: Test);
        // The released frame's streams never end, so there is no idling to wait for.
        Until(() =>
        {
            engine.Completions();
            return Read(engine, "String(out)") != "undefined";
        });
        Assert.Equal("ok", Read(engine, "out"));
    }

    // A body whose bytes start and never end.
    private sealed class Endless : IWasmStreamingBody
    {
        public void Read(WasmStreamingSink sink) => sink.Write([0, 97, 115, 109]);

        public void Cancel()
        {
        }
    }

    // A host's bridge that stops a page's script drops the job that would end a compile, and with it the delegate.
    [Fact]
    public void ADroppedCompletionGivesItsBytesBack()
    {
        byte[] module = Slow(2_000);
        bool drop = true;
        var engine = new ScriptEngine();
        WasmJavaScript.Install(engine.MainRealm, new WasmJavaScriptOptions
        {
            Limits = WasmLimits.Default with { MaxModuleSize = module.Length + 5_000 },
            TaskBridge = (realm, start, complete) =>
            {
                if (!drop)
                {
                    return JsMarshal.FromTask(realm, "compile", start, (_, result) => complete(result));
                }

                _ = start();
                return realm.NewPromise().Value;
            },
        });
        Run(engine, $"var done = 0, failed = ''; const bytes = new Uint8Array([{string.Join(',', module)}]);" +
            "const go = () => WebAssembly.compile(bytes).then(() => done++, e => failed += e.name)");
        Run(engine, "go(); go()");
        EngineCompiles queued = WasmJavaScript.CompilesOf(engine)!;
        Assert.True(queued.Bytes.Held > 0);

        drop = false;
        Until(() =>
        {
            // Refused while the dropped ones are still being compiled.
            Run(engine, "failed = ''; go()");
            engine.Idle();
            return Read(engine, "String(done)") != "0";
        });

        // Room is made as it is needed, and two at once need all of it.
        Run(engine, "done = 0, failed = ''; go(); go()");
        engine.Idle();
        Assert.Equal("2,", Read(engine, "[done, failed].join()"));
    }

    // What waits to be delivered when an interrupt comes is delivered afterwards.
    [Fact]
    public void AnInterruptDoesNotLeaveBytesCounted()
    {
        byte[] module = Slow(2_000);
        var engine = new ScriptEngine();
        WasmJavaScript.Install(engine.MainRealm, new WasmJavaScriptOptions
        {
            Limits = WasmLimits.Default with { MaxModuleSize = module.Length + 5_000 },
        });
        Run(engine, $"var done = 0, failed = ''; const bytes = new Uint8Array([{string.Join(',', module)}]);" +
            "const go = () => WebAssembly.compile(bytes).then(() => done++, e => failed += e.name)");
        Run(engine, "go(); go()");

        // Both are compiled and waiting for the engine by then.
        Thread.Sleep(2_000);
        engine.Interrupt();
        Assert.ThrowsAny<JsLimitException>(() => engine.Completions());
        engine.ClearInterrupt();

        Until(() =>
        {
            engine.Completions();
            return Read(engine, "String(done)") == "2";
        });
        Assert.Equal(0, WasmJavaScript.CompilesOf(engine)!.Bytes.Held);

        Run(engine, "go()");
        engine.Idle();
        Assert.Equal("3,", Read(engine, "[done, failed].join()"));
        Assert.Equal(0, WasmJavaScript.CompilesOf(engine)!.Bytes.Held);
    }

    [Fact]
    public void ABridgeThatThrowsLeavesNoBytesCounted()
    {
        var engine = new ScriptEngine();
        WasmJavaScript.Install(engine.MainRealm, new WasmJavaScriptOptions
        {
            TaskBridge = (_, _, _) => throw new InvalidOperationException("no bridge"),
        });
        Record.Exception(() => Run(engine, "WebAssembly.compile(new Uint8Array([0,97,115,109,1,0,0,0])).catch(() => {})"));
        Assert.Equal(0, WasmJavaScript.CompilesOf(engine)!.Bytes.Held);
    }

    // The realm is collected while its compile still waits for a turn. The engine counts on hearing of it.
    [Fact]
    public void AReleasedRealmsWaitingCompileStillEnds()
    {
        ScriptEngine engine = Engine(Slow(20_000));
        Run(engine, "compile(8)");
        CompileInReleasedRealm(engine);
        for (int i = 0; i < 3; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        engine.Idle();
        Assert.Equal("8", Read(engine, "done"));
        Assert.Equal(0, WasmJavaScript.CompilesOf(engine)!.Bytes.Held);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void CompileInReleasedRealm(ScriptEngine engine)
    {
        JsRealm frame = engine.CreateRealm();
        WasmJavaScript.Install(frame);
        frame.Evaluate("WebAssembly.compile(new Uint8Array([0,97,115,109,1,0,0,0])); 0", cancellationToken: Test);
        engine.ReleaseRealm(frame);
    }

    // A released realm's compile may be far down the queue; its bytes must not fill the room until its turn.
    [Fact]
    public void AReleasedRealmsWaitingCompileGivesItsRoomBack()
    {
        // Slow ones ahead in the queue, and a large one that is quick.
        byte[] slow = Slow(20_000);
        byte[] padded = [0, 97, 115, 109, 1, 0, 0, 0, 0, 0x80, 0x80, 0x20, 0, .. new byte[(1 << 19) - 1]];
        var options = new WasmJavaScriptOptions
        {
            Limits = WasmLimits.Default with { MaxModuleSize = (8 * slow.Length + padded.Length) / 2 + 100_000 },
        };
        var engine = new ScriptEngine();
        JsRealm frame = engine.CreateRealm();
        WasmJavaScript.Install(engine.MainRealm, options);
        WasmJavaScript.Install(frame, options);
        engine.MainRealm.DefineData(engine.MainRealm.Global, "slow", JsValue.FromObject(engine.MainRealm.NewArrayBuffer(slow)));
        engine.MainRealm.DefineData(engine.MainRealm.Global, "padded", JsValue.FromObject(engine.MainRealm.NewArrayBuffer((byte[])padded.Clone())));
        frame.DefineData(frame.Global, "padded", JsValue.FromObject(frame.NewArrayBuffer(padded)));
        Run(engine, "var out = []; const go = b => WebAssembly.compile(b).then(() => out.push('ok'), e => out.push(e.name)); " +
            "for (let i = 0; i < 8; i++) go(slow)");
        frame.Evaluate("WebAssembly.compile(padded); 0", cancellationToken: Test);
        engine.ReleaseRealm(frame);

        Run(engine, "go(padded)");
        engine.Idle();
        Assert.Equal("ok,ok,ok,ok,ok,ok,ok,ok,ok", Read(engine, "out.join()"));
        Assert.Equal(0, WasmJavaScript.CompilesOf(engine)!.Bytes.Held);
    }

    // Turns stop inside a body and go on there; the error is still that of the first function that has one.
    [Fact]
    public async Task ABackgroundCompileReportsWhatCompileDoes()
    {
        string values = string.Concat(Enumerable.Repeat(" i32", 1000));
        string slow = $"(func {string.Concat(Enumerable.Repeat("call $make call $take ", 2000))})";
        byte[] module = WasmText.ToBinary(
            $"(module (func $make (result{values}) unreachable) (func $take (param{values})) " +
            $"{slow}{slow}{slow} (func {slow[6..^1]} i32.add) {string.Concat(Enumerable.Repeat("(func drop)", 100))})");
        string expected = Assert.Throws<WasmCompileException>(() => WasmModule.Compile(module)).Message;
        WasmCompileException error = await Assert.ThrowsAsync<WasmCompileException>(
            () => WasmModule.CompileAsync(module, cancellationToken: Test));
        Assert.Equal(expected, error.Message);

        WasmModule good = await WasmModule.CompileAsync(Slow(20_000), cancellationToken: Test);
        Assert.Empty(good.Exports);
    }
}

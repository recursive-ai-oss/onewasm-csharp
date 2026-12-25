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
        Assert.InRange(CompileScheduler.Workers, 1, CompileScheduler.Limit);

        ScriptEngine other = Engine([0, 97, 115, 109, 1, 0, 0, 0]);
        Run(other, "compile(1)");
        other.RunUntilIdle(Test);
        Assert.Equal("1", Read(other, "done"));

        // The first engine's are still nearly all to do.
        Assert.True(CompileScheduler.Waiting(queued.Owner) > 16);
        Assert.InRange(CompileScheduler.Workers, 1, CompileScheduler.Limit);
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
        engine.RunUntilIdle(Test);
        Assert.Equal("ok,ok,CompileError", Read(engine, "out.join()"));

        // What is done holds nothing.
        Run(engine, "go(3)");
        engine.RunUntilIdle(Test);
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
            engine.RunHostCompletions(Test);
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

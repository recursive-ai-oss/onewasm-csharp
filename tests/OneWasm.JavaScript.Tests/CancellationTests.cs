using RecursiveAI.OneEcma;
using RecursiveAI.OneWasm.Text;

namespace RecursiveAI.OneWasm.JavaScript.Tests;

/// <summary><see cref="WasmJavaScriptOptions.CompileCancellation"/>: a page that goes away while its engine runs on.</summary>
public sealed class CancellationTests
{
    // A response is the text 'whole', whose bytes all arrive at once, or 'slow', whose end the test says.
    private sealed class Source
    {
        public byte[] Bytes = [0, 97, 115, 109, 1, 0, 0, 0];
        public int Accepted;
        public int Cancels;
        public WasmStreamingSink? Sink;

        public IWasmStreamingBody Accept(JsRealm realm, JsValue response)
        {
            Accepted++;
            return new Body(this, response.AsString == "whole");
        }

        private sealed class Body(Source source, bool whole) : IWasmStreamingBody
        {
            public void Read(WasmStreamingSink sink)
            {
                source.Sink = sink;
                sink.Write(source.Bytes);
                if (whole)
                {
                    sink.Complete();
                }
            }

            public void Cancel() => source.Cancels++;
        }
    }

    // A page that writes down whatever of its own runs because of the promise.
    private const string Page = """
        var ran = '';
        const bytes = new Uint8Array([0,97,115,109,1,0,0,0]);
        const watch = p => { p.then(() => { ran += 'fulfilled;' }, () => { ran += 'rejected;' }); };
        """;

    private static CancellationToken Test => TestContext.Current.CancellationToken;

    private static (ScriptEngine Engine, JsRealm Gone, JsRealm Stays) Pages(
        Source source, CancellationToken cancellation, WasmTaskBridge? bridge = null)
    {
        var engine = new ScriptEngine();
        JsRealm gone = engine.CreateRealm();
        JsRealm stays = engine.CreateRealm();
        WasmJavaScript.Install(gone, new WasmJavaScriptOptions
        {
            CompileCancellation = cancellation,
            StreamingSource = source.Accept,
            TaskBridge = bridge,
        });
        WasmJavaScript.Install(stays, new WasmJavaScriptOptions { StreamingSource = new Source().Accept });
        gone.Evaluate(Page, cancellationToken: Test);
        stays.Evaluate(Page, cancellationToken: Test);
        return (engine, gone, stays);
    }

    private static string Ran(ScriptEngine engine, JsRealm realm) =>
        engine.ToDisplayString(realm.Evaluate("ran", cancellationToken: Test));

    [Theory]
    [InlineData("WebAssembly.compile(bytes)")]
    [InlineData("WebAssembly.compile(new Uint8Array(3))")]
    [InlineData("WebAssembly.instantiate(bytes)")]
    [InlineData("WebAssembly.compileStreaming('whole')")]
    [InlineData("WebAssembly.instantiateStreaming('whole')")]
    [InlineData("WebAssembly.compileStreaming('slow')")]
    public void PromisesOfACancelledPageStayUnsettled(string call)
    {
        using var cancel = new CancellationTokenSource();
        var source = new Source();
        (ScriptEngine engine, JsRealm gone, JsRealm stays) = Pages(source, cancel.Token);
        gone.Evaluate($"watch({call}); 0", cancellationToken: Test);
        engine.RunJobs(Test);

        // Whether or not the module is ready by now, nothing of the page has been told.
        cancel.Cancel();
        engine.RunUntilIdle(Test);
        Assert.Equal("", Ran(engine, gone));

        // A call made afterwards, and the other page.
        gone.Evaluate($"watch({call}); 0", cancellationToken: Test);
        stays.Evaluate("watch(WebAssembly.compile(bytes)); watch(WebAssembly.compileStreaming('whole')); 0", cancellationToken: Test);
        engine.RunUntilIdle(Test);
        Assert.Equal("", Ran(engine, gone));
        Assert.Equal("fulfilled;fulfilled;", Ran(engine, stays));
    }

    [Fact]
    public void TheWorkEndsAsTheTokenIsCancelled()
    {
        using var cancel = new CancellationTokenSource();
        var tasks = new List<Task<object>>();
        var source = new Source();
        (ScriptEngine engine, JsRealm gone, _) = Pages(source, cancel.Token, (realm, start, complete) =>
        {
            Task<object> task = start();
            tasks.Add(task);
            return JsMarshal.FromTask(realm, "compile", () => task, (_, result) => complete(result));
        });

        // Valid modules of many instructions, more of them than the pool has threads for at once.
        string calls = string.Concat(Enumerable.Repeat("call $make call $take ", 3000));
        string values = string.Concat(Enumerable.Repeat(" i32", 1000));
        byte[] module = WasmText.ToBinary($"(module (func $make (result{values}) unreachable) (func $take (param{values})) (func {calls}))");
        gone.Evaluate($"const big = new Uint8Array([{string.Join(',', module)}]); for (let i = 0; i < 64; i++) watch(WebAssembly.compile(big)); 0", cancellationToken: Test);
        source.Bytes = module;
        gone.Evaluate("watch(WebAssembly.compileStreaming('slow')); watch(WebAssembly.compileStreaming('whole')); 0", cancellationToken: Test);
        engine.RunJobs(Test);

        cancel.Cancel();

        // The compile() ones end inside Cancel; a streaming one's outcome follows from the pool.
        Assert.All(tasks.Take(64), task => Assert.True(task.IsCompletedSuccessfully));
        engine.RunUntilIdle(Test);
        Assert.All(tasks, task => Assert.True(task.IsCompletedSuccessfully));
        Assert.Equal("", Ran(engine, gone));
    }

    // Such as a host's own, which stops waiting with task.WaitAsync.
    [Fact]
    public void ABridgeThatFailsItsTaskSettlesNothingEither()
    {
        using var cancel = new CancellationTokenSource();
        (ScriptEngine engine, JsRealm gone, _) = Pages(new Source(), cancel.Token, (realm, start, complete) =>
            JsMarshal.FromTask(realm, "compile", () => start().ContinueWith<object>(
                _ => throw new InvalidOperationException("gone"), Test, TaskContinuationOptions.None, TaskScheduler.Default),
                (_, result) => complete(result)));
        gone.Evaluate("watch(WebAssembly.compile(bytes)); watch(WebAssembly.compileStreaming('whole')); 0", cancellationToken: Test);
        engine.RunJobs(Test);
        cancel.Cancel();
        engine.RunUntilIdle(Test);
        Assert.Equal("", Ran(engine, gone));
    }

    [Fact]
    public void TheSourceIsLeftAloneExceptByALaterWrite()
    {
        using var cancel = new CancellationTokenSource();
        var source = new Source();
        (ScriptEngine engine, JsRealm gone, _) = Pages(source, cancel.Token);
        gone.Evaluate("watch(WebAssembly.compileStreaming('slow')); 0", cancellationToken: Test);
        engine.RunJobs(Test);
        cancel.Cancel();
        Assert.Equal(0, source.Cancels);
        source.Sink!.Write([0]);
        source.Sink.Write([0]);
        Assert.Equal(1, source.Cancels);

        gone.Evaluate("watch(WebAssembly.compileStreaming('slow')); 0", cancellationToken: Test);
        engine.RunUntilIdle(Test);
        Assert.Equal((1, 1), (source.Accepted, source.Cancels));
    }
}

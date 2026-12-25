using RecursiveAI.OneEcma;
using RecursiveAI.OneWasm.Text;

namespace RecursiveAI.OneWasm.JavaScript.Tests;

/// <summary>compileStreaming and instantiateStreaming, over a host whose responses are <c>{ bytes }</c> objects.</summary>
public sealed class StreamingTests
{
    private sealed class Host
    {
        public int PieceSize = 3;
        public bool Later;
        public int Reads;
        public int Cancels;
        public WasmStreamingSink? Sink;
        public byte[] Bytes = [];

        public IWasmStreamingBody Accept(JsRealm realm, JsValue response)
        {
            JsValue bytes = response.IsObject ? realm.Get(response.AsObject!, "bytes") : JsValue.Undefined;
            return bytes.IsObject
                ? new Body(this, realm.GetBytes(bytes.AsObject!).ToArray())
                : throw realm.NewException("TypeError", "not a response");
        }

        private sealed class Body(Host host, byte[] bytes) : IWasmStreamingBody
        {
            private bool _cancelled;

            public void Read(WasmStreamingSink sink)
            {
                host.Reads++;
                (host.Sink, host.Bytes) = (sink, bytes);
                if (host.Later)
                {
                    return;
                }

                for (int at = 0; at < bytes.Length && !_cancelled; at += host.PieceSize)
                {
                    sink.Write(bytes.AsSpan(at, Math.Min(host.PieceSize, bytes.Length - at)));
                }

                if (!_cancelled)
                {
                    sink.Complete();
                }
            }

            public void Cancel()
            {
                _cancelled = true;
                host.Cancels++;
            }
        }
    }

    // (func (export "add") (param i32 i32) (result i32) ...)
    private const string Modules = """
        const bytes = new Uint8Array([0,97,115,109, 1,0,0,0, 1,7,1,96,2,127,127,1,127, 3,2,1,0,
          7,7,1,3,97,100,100,0,0, 10,9,1,7,0,32,0,32,1,106,11]);
        const response = { bytes };
        var out;
        const show = p => p.then(v => { out = 'ok ' + v.constructor.name; }, e => { out = e.constructor?.name + ': ' + (e.message ?? e); });
        """;

    private static ScriptEngine Engine(Host host, Func<string?>? refuse = null, WasmLimits? limits = null, EngineLimits? engineLimits = null)
    {
        var options = new WasmJavaScriptOptions
        {
            StreamingSource = host.Accept,
            RefuseCompile = refuse,
            Limits = limits ?? WasmLimits.Default,
        };
        var engine = new ScriptEngine(new ScriptEngineOptions
        {
            Configure = e => WasmJavaScript.Install(e.MainRealm, options),
            Limits = engineLimits ?? new EngineLimits(),
        });
        Run(engine, Modules);
        return engine;
    }

    private static string Run(ScriptEngine engine, string script)
    {
        JsValue value = engine.Evaluate(script, cancellationToken: TestContext.Current.CancellationToken);
        engine.Idle();
        return engine.ToDisplayString(value);
    }

    private static string Outcome(ScriptEngine engine, string promise)
    {
        Run(engine, $"out = 'pending'; show({promise}); 0");
        return Run(engine, "out");
    }

    [Fact]
    public void TheFunctionsExistOnlyWithASource()
    {
        var engine = new ScriptEngine(new ScriptEngineOptions { Configure = e => WasmJavaScript.Install(e.MainRealm) });
        Assert.Equal("undefined,undefined", Run(engine, "`${typeof WebAssembly.compileStreaming},${typeof WebAssembly.instantiateStreaming}`"));
        Assert.Equal("1,1", Run(Engine(new Host()), "`${WebAssembly.compileStreaming.length},${WebAssembly.instantiateStreaming.length}`"));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(5)]
    [InlineData(1000)]
    public void CompilesAndInstantiatesWhatArrives(int pieceSize)
    {
        var host = new Host { PieceSize = pieceSize };
        ScriptEngine engine = Engine(host);
        Assert.Equal("ok Module", Outcome(engine, "WebAssembly.compileStreaming(response)"));
        Run(engine, "WebAssembly.instantiateStreaming(Promise.resolve(response)).then(r => { out = `${r.instance.exports.add(2, 3)} ${r.module instanceof WebAssembly.Module}`; }); 0");
        Assert.Equal("5 true", Run(engine, "out"));
        Assert.Equal((2, 0), (host.Reads, host.Cancels));
    }

    [Fact]
    public void ASlowSourceSettlesThePromiseWhenItEnds()
    {
        var host = new Host { Later = true };
        ScriptEngine engine = Engine(host);
        engine.Evaluate("out = 'pending'; show(WebAssembly.compileStreaming(response)); 0", cancellationToken: TestContext.Current.CancellationToken);
        engine.RunJobs(TestContext.Current.CancellationToken);
        WasmStreamingSink sink = host.Sink!;
        sink.Write(host.Bytes.AsSpan(0, 10));
        engine.RunJobs(TestContext.Current.CancellationToken);
        Assert.Equal("pending", engine.ToDisplayString(engine.Evaluate("out", cancellationToken: TestContext.Current.CancellationToken)));
        sink.Write(host.Bytes.AsSpan(10));
        sink.Complete();
        sink.Fail(JsValue.FromString("too late"));
        Run(engine, "0");
        Assert.Equal("ok Module", Run(engine, "out"));
    }

    [Fact]
    public void FailuresRejectWithTheRightReason()
    {
        var host = new Host();
        ScriptEngine engine = Engine(host);
        Assert.Equal("Error: no network", Outcome(engine, "WebAssembly.compileStreaming(Promise.reject(new Error('no network')))"));
        Assert.Equal("TypeError: not a response", Outcome(engine, "WebAssembly.compileStreaming(42)"));
        Assert.StartsWith("TypeError: ", Outcome(engine, "WebAssembly.compileStreaming()"));
        Assert.StartsWith("TypeError: ", Outcome(engine, "WebAssembly.instantiateStreaming(response, 1)"));
        Assert.StartsWith("TypeError: ", Outcome(engine, "WebAssembly.compileStreaming(response, 1)"));
        Assert.Equal(0, host.Reads);

        // A truncated module, with compile()'s own message.
        string expected = Outcome(engine, "WebAssembly.compile(bytes.slice(0, 20))");
        Assert.StartsWith("CompileError: ", expected);
        Assert.Equal(
            expected.Replace(".compile:", ".compileStreaming:").Replace("CompileError: ", "CompileError: WebAssembly.compileStreaming: "),
            Outcome(engine, "WebAssembly.compileStreaming({ bytes: bytes.slice(0, 20) })"));

        // A source that fails midway.
        host.Later = true;
        engine.Evaluate("out = 'pending'; show(WebAssembly.compileStreaming(response)); 0", cancellationToken: TestContext.Current.CancellationToken);
        engine.RunJobs(TestContext.Current.CancellationToken);
        host.Sink!.Write(host.Bytes.AsSpan(0, 10));
        host.Sink.Fail(JsValue.FromString("aborted"));
        host.Sink.Write(host.Bytes);
        host.Sink.Complete();
        Run(engine, "0");
        Assert.Equal("String: aborted", Run(engine, "out"));
    }

    [Fact]
    public void RefusalIsAskedBeforeTheBodyIsReadAndCancelsIt()
    {
        var host = new Host();
        ScriptEngine engine = Engine(host, () => "not here");
        Assert.Equal("CompileError: WebAssembly.instantiateStreaming: not here", Outcome(engine, "WebAssembly.instantiateStreaming(response)"));
        Assert.Equal((0, 1), (host.Reads, host.Cancels));
    }

    [Fact]
    public void ABodyTooLargeIsCancelledEarly()
    {
        var host = new Host();
        ScriptEngine engine = Engine(host, limits: WasmLimits.Default with { MaxModuleSize = 16 });
        Assert.Equal(
            "CompileError: WebAssembly.compileStreaming: The module is larger than 16 bytes.",
            Outcome(engine, "WebAssembly.compileStreaming(response)"));
        Assert.Equal((1, 1), (host.Reads, host.Cancels));
    }

    [Fact]
    public void APieceTheEngineHasNoRoomForEndsTheRunAndSettlesNothing()
    {
        var host = new Host { Later = true };
        ScriptEngine engine = Engine(host, engineLimits: new EngineLimits { MaxAllocatedBytes = 64 << 20 });
        engine.Evaluate(
            "out = 'pending'; show(WebAssembly.compileStreaming(response)); 0",
            cancellationToken: TestContext.Current.CancellationToken);
        engine.RunJobs(TestContext.Current.CancellationToken);

        // A count of its own for the piece: the engine's never goes down.
        JsLimitException limit = Assert.Throws<JsLimitException>(
            () => engine.RunWithBudget(() => host.Sink!.Write(new byte[96 << 20]), freshAllocation: true));
        Run(engine, "0");

        Assert.Equal(LimitKind.Memory, limit.Kind);
        Assert.Equal(1, host.Cancels);

        // OneEcma lets script catch no limit, so a task that ends with one settles nothing.
        engine.RunUntilIdle(TestContext.Current.CancellationToken);
        Assert.Equal("pending", Run(engine, "out"));
    }

    [Fact]
    public void CompileOptionsAndImportsWorkAsForBytes()
    {
        ScriptEngine engine = Engine(new Host());
        byte[] module = WasmText.ToBinary("""
            (module (import "str" "hello" (global externref)) (import "env" "f" (func)) (export "s" (global 0)))
            """);
        Run(engine, $"const other = {{ bytes: new Uint8Array([{string.Join(',', module)}]) }}; 0");
        Assert.StartsWith("TypeError: ", Outcome(engine, "WebAssembly.instantiateStreaming(other)"));
        Assert.StartsWith("LinkError: ", Outcome(engine, "WebAssembly.instantiateStreaming(other, { str: { hello: 'x' }, env: { f: 1 } })"));
        Run(engine, "WebAssembly.instantiateStreaming(other, { env: { f() {} } }, { importedStringConstants: 'str' }).then(r => { out = r.instance.exports.s.value; }); 0");
        Assert.Equal("hello", Run(engine, "out"));
    }

    [Fact]
    public void SeveralMemoriesAndWideAddressesArrive()
    {
        ScriptEngine engine = Engine(new Host());
        byte[] module = WasmText.ToBinary("""
            (module (memory (export "a") i64 1) (memory (export "b") 2) (table (export "t") i64 3 funcref))
            """);
        Run(engine, $"const other = {{ bytes: new Uint8Array([{string.Join(',', module)}]) }}; 0");
        Run(engine, "WebAssembly.instantiateStreaming(other).then(r => { const x = r.instance.exports; out = `${x.a.buffer.byteLength} ${x.b.buffer.byteLength} ${typeof x.a.grow(0n)} ${x.t.length === 3n}`; }); 0");
        Assert.Equal("65536 131072 bigint true", Run(engine, "out"));
    }

    [Fact]
    public void PageScriptHasNoSayInTheReactions()
    {
        ScriptEngine engine = Engine(new Host());
        Run(engine, """
            const source = Promise.resolve(response), then = Promise.prototype.then;
            let calls = 0;
            Promise.prototype.then = function () { calls++; throw new Error('patched'); };
            const made = WebAssembly.compileStreaming(source);
            Promise.prototype.then = then;
            made.then(m => { out = `${m instanceof WebAssembly.Module} ${calls}`; });
            0
            """);
        Assert.Equal("true 0", Run(engine, "out"));
    }

    [Fact]
    public void ObjectPrototypeThenIsReadAsOftenAsWithBytes()
    {
        ScriptEngine engine = Engine(new Host());
        Run(engine, """
            var reads;
            const count = start => {
              reads = 0;
              Object.defineProperty(Object.prototype, 'then', { configurable: true, get() { if (this instanceof WebAssembly.Module || this?.instance) reads++; } });
              start().then(() => { delete Object.prototype.then; });
            };
            0
            """);
        string Reads(string start)
        {
            Run(engine, $"count(() => {start}); 0");
            return Run(engine, "reads");
        }

        Assert.Equal("1", Reads("WebAssembly.compile(bytes)"));
        Assert.Equal("1", Reads("WebAssembly.compileStreaming(response)"));
        Assert.Equal(Reads("WebAssembly.instantiate(bytes)"), Reads("WebAssembly.instantiateStreaming(response)"));
    }

    [Fact]
    public void TheSourceIsConvertedBeforeTheOptionsAreRead()
    {
        ScriptEngine engine = Engine(new Host());
        Run(engine, """
            const seen = [];
            const source = { get then() { seen.push('then'); } };
            const options = { get builtins() { seen.push('options'); return []; } };
            show(WebAssembly.compileStreaming(source, options));
            show(WebAssembly.instantiateStreaming(source, {}, options));
            0
            """);
        Assert.Equal("then,options,then,options", Run(engine, "`${seen}`"));
    }

    [Fact]
    public async Task ARunReplays()
    {
        static void Configure(ScriptEngine e) =>
            WasmJavaScript.Install(e.MainRealm, new WasmJavaScriptOptions { StreamingSource = new Host().Accept });
        var engine = new ScriptEngine(new ScriptEngineOptions { Configure = Configure });
        await engine.EvaluateAsync(
            Modules + "(async () => { const { instance } = await WebAssembly.instantiateStreaming(response); globalThis.total = instance.exports.add(20, 22); })()",
            cancellationToken: TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromMinutes(1), TestContext.Current.CancellationToken);

        Assert.Equal("42", Run(engine, "total"));
        Assert.Null(engine.RecordLog.NotReplayableReason);
        ReplayResult replay = ScriptEngine.Replay(
            engine.RecordLog, new ReplayOptions { Configure = Configure }, TestContext.Current.CancellationToken);
        Assert.Null(replay.Exception);
        Assert.Null(replay.Limit);
    }
}

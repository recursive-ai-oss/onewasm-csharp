using System.Runtime.CompilerServices;
using RecursiveAI.OneEcma;
using RecursiveAI.OneWasm.Text;

namespace RecursiveAI.OneWasm.JavaScript.Tests;

// A Module sent from one engine to another, as postMessage sends one to a worker.
public class ModuleTransferTests
{
    private static readonly byte[] Guest = WasmText.ToBinary("""
        (module
          (import "env" "base" (global $base i32))
          (import "wasm:js-string" "length" (func $length (param externref) (result i32)))
          (import "text" "hello" (global $hello (ref extern)))
          (func (export "sum") (param i32) (result i32) (local $i i32) (local $sum i32)
            (block $done (loop $next
              (br_if $done (i32.ge_u (local.get $i) (local.get 0)))
              (local.set $sum (i32.add (local.get $sum) (local.get $i)))
              (local.set $i (i32.add (local.get $i) (i32.const 1)))
              (br $next)))
            (i32.add (local.get $sum) (global.get $base)))
          (func (export "greeting") (result i32) (call $length (global.get $hello))))
        """);

    // A custom section named "note" holding one byte, after the module.
    private static readonly byte[] WithNote = [.. Guest, 0, 6, 4, (byte)'n', (byte)'o', (byte)'t', (byte)'e', 7];

    private const string Describe = """
        [JSON.stringify(WebAssembly.Module.imports(m)), JSON.stringify(WebAssembly.Module.exports(m)),
         new Uint8Array(WebAssembly.Module.customSections(m, 'note')[0]).join()].join(' ')
        """;

    private const string Use =
        "var x = new WebAssembly.Instance(m, { env: { base: 1 } }).exports; var r; "
        + "for (let i = 0; i < 3000; i++) r = x.sum(1000); [r, x.greeting()].join()";

    private static ScriptEngine Engine(
        WasmLimits? limits = null, EngineLimits? engineLimits = null, Func<string?>? refuse = null)
    {
        var options = new ScriptEngineOptions
        {
            Configure = e => WasmJavaScript.Install(
                e.MainRealm,
                new WasmJavaScriptOptions { Limits = limits ?? WasmLimits.Default, RefuseCompile = refuse }),
        };
        if (engineLimits is not null)
        {
            options.Limits = engineLimits;
        }

        return new ScriptEngine(options);
    }

    private static string Run(ScriptEngine engine, string script, bool drain = false)
    {
        if (drain)
        {
            engine.Evaluate(script);
            engine.RunUntilIdle();
            script = "r";
        }

        return engine.ToDisplayString(engine.Evaluate(script));
    }

    private static JsValue Value(ScriptEngine engine, string script) => engine.Evaluate(script);

    private static void Define(ScriptEngine engine, string name, JsObject value) =>
        engine.MainRealm.DefineData(engine.MainRealm.Global, name, JsValue.FromObject(value), JsAttributes.Method);

    private static ScriptEngine Sender(byte[] bytes, WasmLimits? limits = null)
    {
        ScriptEngine engine = Engine(limits);
        Define(engine, "bytes", engine.MainRealm.NewArrayBuffer(bytes.ToArray()));
        Run(engine, "var m = new WebAssembly.Module(bytes, { builtins: ['js-string'], importedStringConstants: 'text' });");
        return engine;
    }

    private static WasmModulePayload Take(ScriptEngine engine) => WasmJavaScript.GetModule(Value(engine, "m"))!;

    [Fact]
    public async Task AReceivedModuleBehavesAsTheSentOne()
    {
        ScriptEngine sender = Sender(WithNote);
        WasmModulePayload payload = Take(sender);
        string described = Run(sender, Describe);
        Assert.Null(WasmJavaScript.GetModule(Value(sender, "bytes")));
        Assert.Null(WasmJavaScript.GetModule(JsValue.Undefined));

        // Each engine on a thread of its own, both running the one module at once.
        using var start = new Barrier(2);
        Task<string> there = Task.Factory.StartNew(
            () =>
            {
                // A receiver that may not compile still receives.
                ScriptEngine receiver = Engine(refuse: () => "no compiling here");
                Define(receiver, "m", WasmJavaScript.NewModule(receiver.MainRealm, payload));
                Assert.Equal("true", Run(receiver, "m instanceof WebAssembly.Module"));
                Assert.Equal(described, Run(receiver, Describe));
                start.SignalAndWait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
                return Run(receiver, Use);
            },
            TestContext.Current.CancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        Task<string> here = Task.Factory.StartNew(
            () =>
            {
                start.SignalAndWait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
                return Run(sender, Use);
            },
            TestContext.Current.CancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        Assert.Equal(["499501,5", "499501,5"], await Task.WhenAll(there, here));
    }

    [Fact]
    public void AModuleTheReceiverCouldNotHaveCompiledIsRefused()
    {
        WasmModulePayload payload = Take(Sender(WithNote));

        // Stricter limits: validated again, and refused only if the module does not fit them.
        ScriptEngine fits = Engine(new WasmLimits { MaxLocals = 3 });
        Assert.NotNull(WasmJavaScript.NewModule(fits.MainRealm, payload));
        ScriptEngine strict = Engine(new WasmLimits { MaxLocals = 2 });
        Assert.Equal(
            WasmLimitKind.Locals,
            Assert.Throws<WasmLimitException>(() => WasmJavaScript.NewModule(strict.MainRealm, payload)).Kind);
        ScriptEngine small = Engine(new WasmLimits { MaxModuleSize = 16 });
        Assert.Equal(
            WasmLimitKind.ModuleSize,
            Assert.Throws<WasmLimitException>(() => WasmJavaScript.NewModule(small.MainRealm, payload)).Kind);

        // A feature the realm does not offer. Script cannot compile such a module, so it is compiled here.
        var threads = new WasmModulePayload(
            WasmModule.Compile(WasmText.ToBinary("(module (memory 1 1 shared))")), CompileOptions.None);
        Assert.Throws<WasmCompileException>(() => WasmJavaScript.NewModule(fits.MainRealm, threads));

        var bare = new ScriptEngine();
        Assert.Throws<InvalidOperationException>(() => WasmJavaScript.NewModule(bare.MainRealm, payload));
    }

    [Fact]
    public void TheReceiverIsChargedTheModuleSizeEachTime()
    {
        // A megabyte of custom section.
        byte[] large = [.. WithNote, 0, 0x80, 0x80, 0x40, 1, (byte)'x', .. new byte[(1 << 20) - 2]];
        WasmModulePayload payload = Take(Sender(large));
        ScriptEngine receiver = Engine(engineLimits: new EngineLimits { MaxAllocatedBytes = 3 << 20 });

        WasmJavaScript.NewModule(receiver.MainRealm, payload);
        WasmJavaScript.NewModule(receiver.MainRealm, payload);
        Assert.Throws<JsLimitException>(() => WasmJavaScript.NewModule(receiver.MainRealm, payload));

        ScriptEngine gone = Engine();
        gone.Terminate();
        Assert.Throws<JsLimitException>(() => WasmJavaScript.NewModule(gone.MainRealm, payload));
    }

    // A megabyte of custom section after the module.
    private static readonly byte[] Megabyte = [.. WithNote, 0, 0x80, 0x80, 0x40, 1, (byte)'x', .. new byte[(1 << 20) - 2]];

    [Fact]
    public void TheModulesScriptKeepsAreChargedToTheStore()
    {
        ScriptEngine engine = Engine(new WasmLimits { MaxStoreBytes = 8 << 20 });
        Define(engine, "bytes", engine.MainRealm.NewArrayBuffer(Megabyte.ToArray()));

        // Kept modules are refused once they fill the store, whichever way they are made.
        const string Keep = "var kept = [], why; try { for (let i = 0; i < 100; i++) kept.push(new WebAssembly.Module(bytes)); } "
            + "catch (e) { why = e.constructor.name; } [why, kept.length > 0 && kept.length < 8].join()";
        Assert.Equal("CompileError,true", Run(engine, Keep));
        Assert.Equal("CompileError", Run(engine, "var r; WebAssembly.compile(bytes).catch(e => r = e.constructor.name); r", drain: true));

        // Once they are dropped and collected there is room again. The store collects at most once a second.
        Run(engine, "kept = null");
        Thread.Sleep(1100);
        Assert.Equal("ok", Run(engine, "for (let i = 0; i < 40; i++) { new WebAssembly.Module(bytes); } 'ok'"));
    }

    [Fact]
    public void AModuleIsChargedToTheReceivingStoreOnce()
    {
        WasmModulePayload payload = Take(Sender(Megabyte));
        ScriptEngine receiver = Engine(new WasmLimits { MaxStoreBytes = 3 << 20 });
        JsObject[] kept = [.. Enumerable.Range(0, 10).Select(_ => WasmJavaScript.NewModule(receiver.MainRealm, payload))];

        ScriptEngine small = Engine(new WasmLimits { MaxStoreBytes = 1 << 19 });
        Assert.Equal(
            WasmLimitKind.Memory,
            Assert.Throws<WasmLimitException>(() => WasmJavaScript.NewModule(small.MainRealm, payload)).Kind);
        GC.KeepAlive(kept);
    }

    [Fact]
    public void NothingKeepsTheSenderAlive()
    {
        (WeakReference sender, WasmModulePayload payload) = SendAndForget();
        ScriptEngine receiver = Engine();
        Define(receiver, "m", WasmJavaScript.NewModule(receiver.MainRealm, payload));
        Assert.Equal("499501,5", Run(receiver, Use));

        // A background compile of the sender's may hold it a moment longer.
        for (int i = 0; sender.IsAlive && i < 200; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            Thread.Sleep(10);
        }

        Assert.False(sender.IsAlive);
        GC.KeepAlive(receiver);
    }

    // The sender has run the module, so that whatever is kept with a module for running it is there.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference, WasmModulePayload) SendAndForget()
    {
        ScriptEngine engine = Sender(WithNote);
        Run(engine, Use);
        return (new WeakReference(engine), Take(engine));
    }
}

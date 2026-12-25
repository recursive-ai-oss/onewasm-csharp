#pragma warning disable xUnit1051
using System.Diagnostics;
using System.Runtime.CompilerServices;
using RecursiveAI.OneEcma;
using RecursiveAI.OneWasm.Validation;

namespace RecursiveAI.OneWasm.JavaScript.Tests;

/// <summary>What an engine keeps of a realm that was released, such as a removed frame's.</summary>
public class RetentionTests
{
    // Stands for what a host's callbacks capture, such as its document.
    private sealed class Document;

    // A response's body: "whole" arrives at once, and anything else never ends.
    private sealed class Body(bool whole) : IWasmStreamingBody
    {
        public void Read(WasmStreamingSink sink)
        {
            sink.Write([0, 97, 115, 109, 1, 0, 0, 0]);
            if (whole)
            {
                sink.Complete();
            }
        }

        public void Cancel()
        {
        }
    }

    // The first install of the engine, in a realm that is released before this returns. No inlining, so that
    // nothing of it stays on the stack.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference Document, WeakReference Cancellation) UseAndRelease(ScriptEngine engine, JsRealm second, bool deferred, string script, bool hostBridge)
    {
        var document = new Document();
        var cancellation = new CancellationTokenSource();
        JsRealm first = engine.CreateRealm();
        WasmJavaScript.Install(first, new WasmJavaScriptOptions
        {
            DeferUntilUsed = deferred,
            CompileCancellation = cancellation.Token,
            RefuseCompile = () => document.ToString() is null ? "" : null,
            StreamingSource = (_, response) => new Body(document is not null && response.AsString == "whole"),
            TaskBridge = hostBridge
                ? (realm, start, complete) => JsMarshal.FromTask(realm, "compile", start, (_, result) =>
                    document is null ? JsValue.Undefined : complete(result))
                : null,
        });
        WasmJavaScript.Install(second);
        first.Evaluate(script, cancellationToken: TestContext.Current.CancellationToken);
        engine.ReleaseRealm(first);
        return (new WeakReference(document), new WeakReference(cancellation));
    }

    private const string Compile = "WebAssembly.compile(new Uint8Array([0, 97, 115, 109, 1, 0, 0, 0]));";

    private const string Streaming = "WebAssembly.instantiateStreaming('whole');";

    private const string Unfinished = "WebAssembly.compileStreaming('never');";

    [Theory]
    [InlineData(false, Streaming, false)]
    [InlineData(true, Streaming, true)]
    [InlineData(false, Unfinished, false)]
    [InlineData(false, Unfinished, true)]
    [InlineData(false, "0", false)]
    [InlineData(true, "0", false)]
    [InlineData(true, "typeof WebAssembly", true)]
    [InlineData(false, Compile, false)]
    [InlineData(false, Compile, true)]
    [InlineData(false, "WebAssembly.JSTag", false)]
    [InlineData(true, "new WebAssembly.Memory({ initial: 1 }).buffer; new WebAssembly.Tag({ parameters: [] })", false)]
    public void AReleasedFirstRealmLeavesNothingOfItsOptions(bool deferred, string script, bool hostBridge)
    {
        var hold = new ManualResetEventSlim();
        for (int i = 0; script == Unfinished && i <= Validation.CompileScheduler.Limit; i++)
        {
            _ = WasmStreamingCompiler.CompileOwnedAsync(
                [0, 97, 115, 109, 1, 0, 0, 0], WasmLimits.Default, WasmFeatures.All, default,
                () => { hold.Wait(); return false; }, new Validation.CompileOwner());
        }

        Thread.Sleep(500);
        _ = Task.Delay(3000).ContinueWith(_ => hold.Set());
        var engine = new ScriptEngine();
        JsRealm second = engine.CreateRealm();
        (WeakReference document, WeakReference cancellation) = UseAndRelease(engine, second, deferred, script, hostBridge);

        // A compile that was running when its realm was released ends and is dropped. One whose bytes stop coming
        // never does, so there is nothing to wait for.
        if (script == Unfinished)
        {
            engine.Completions();
        }
        else
        {
            engine.Idle();
        }
        // A compile still waiting for a thread holds its cancellation token, and nothing of the realm, until it has had
        // its turn: for a stream that never ends there is nothing else to wait for.
        var waited = Stopwatch.StartNew();
        while ((document.IsAlive || cancellation.IsAlive) && waited.Elapsed < TimeSpan.FromSeconds(60))
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            Thread.Sleep(10);
        }

        // What outlasts the wait is either still to have a thread, which these say, or is held for good.
        CompileOwner owner = WasmJavaScript.CompilesOf(engine)!.Owner;
        string queued = $"after {waited.Elapsed.TotalSeconds:F1} s: {CompileScheduler.Waiting(owner)} turns waiting, "
            + $"{CompileScheduler.Running(owner)} running, {CompileScheduler.Workers} threads";
        Assert.False(document.IsAlive, "The realm's options are alive " + queued);
        Assert.False(cancellation.IsAlive, "The cancellation source is alive " + queued);
        Assert.Equal("true,true,1", engine.ToDisplayString(second.Evaluate(
            """
            const tag = WebAssembly.JSTag;
            [tag === WebAssembly.JSTag, Object.prototype.toString.call(tag) === '[object WebAssembly.Tag]',
             new WebAssembly.Memory({ initial: 1 }).buffer.byteLength / 65536].join()
            """,
            cancellationToken: TestContext.Current.CancellationToken)));
        GC.KeepAlive(engine);
    }
}

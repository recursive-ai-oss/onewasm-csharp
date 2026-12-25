using System.Runtime.CompilerServices;
using RecursiveAI.OneEcma;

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
        var engine = new ScriptEngine();
        JsRealm second = engine.CreateRealm();
        (WeakReference document, WeakReference cancellation) = UseAndRelease(engine, second, deferred, script, hostBridge);

        // A compile that was running when its realm was released ends and is dropped. One whose bytes stop coming
        // never does, so there is nothing to wait for.
        if (script == Unfinished)
        {
            engine.RunHostCompletions(TestContext.Current.CancellationToken);
        }
        else
        {
            engine.RunUntilIdle(TestContext.Current.CancellationToken);
        }
        for (int i = 0; i < 20 && (document.IsAlive || cancellation.IsAlive); i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            Thread.Sleep(10);
        }

        Assert.False(document.IsAlive);
        Assert.False(cancellation.IsAlive);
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

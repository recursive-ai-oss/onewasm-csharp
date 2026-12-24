using System.Runtime.CompilerServices;
using RecursiveAI.OneEcma;

namespace RecursiveAI.OneWasm.JavaScript.Tests;

/// <summary>What an engine keeps of a realm that was released, such as a removed frame's.</summary>
public class RetentionTests
{
    // Stands for what a host's callbacks capture, such as its document.
    private sealed class Document;

    // The first install of the engine, in a realm that is released before this returns. No inlining, so that
    // nothing of it stays on the stack.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference UseAndRelease(ScriptEngine engine, JsRealm second, bool deferred, string script, bool hostBridge)
    {
        var document = new Document();
        JsRealm first = engine.CreateRealm();
        WasmJavaScript.Install(first, new WasmJavaScriptOptions
        {
            DeferUntilUsed = deferred,
            RefuseCompile = () => document.ToString() is null ? "" : null,
            TaskBridge = hostBridge
                ? (realm, start, complete) => JsMarshal.FromTask(realm, "compile", start, (_, result) =>
                    document is null ? JsValue.Undefined : complete(result))
                : null,
        });
        WasmJavaScript.Install(second);
        first.Evaluate(script, cancellationToken: TestContext.Current.CancellationToken);
        engine.ReleaseRealm(first);
        return new WeakReference(document);
    }

    private const string Compile = "WebAssembly.compile(new Uint8Array([0, 97, 115, 109, 1, 0, 0, 0]));";

    [Theory]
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
        WeakReference document = UseAndRelease(engine, second, deferred, script, hostBridge);

        // A compile that was running when its realm was released ends and is dropped.
        engine.RunUntilIdle(TestContext.Current.CancellationToken);
        for (int i = 0; i < 20 && document.IsAlive; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            Thread.Sleep(10);
        }

        Assert.False(document.IsAlive);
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

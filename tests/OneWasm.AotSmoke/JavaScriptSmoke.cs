using RecursiveAI.OneEcma;
using RecursiveAI.OneWasm.JavaScript;
using RecursiveAI.OneWasm.Text;

namespace RecursiveAI.OneWasm.AotSmoke;

internal static class JavaScriptSmoke
{
    private const string Text = """
        (module
          (import "env" "log" (func $log (param i32) (result i32)))
          (memory (export "memory") 1)
          (func (export "run") (param i32) (result i32)
            (i32.store8 (i32.const 0) (local.get 0))
            (call $log (local.get 0)))
          (func (export "trap") unreachable))
        """;

    public static void Run()
    {
        var engine = new ScriptEngine(new ScriptEngineOptions { Configure = e => WasmJavaScript.Install(e.MainRealm) });
        string bytes = string.Join(',', WasmText.ToBinary(Text));
        engine.Evaluate($$"""
            var result = 'pending';
            const seen = [];
            WebAssembly.instantiate(new Uint8Array([{{bytes}}]), { env: { log(x) { seen.push(x); return x + 1; } } })
              .then(({ instance }) => {
                const { run, trap, memory } = instance.exports;
                const returned = run(41);
                let caught;
                try { trap(); } catch (e) { caught = e instanceof WebAssembly.RuntimeError; }
                result = [returned, seen, memory.buffer.byteLength, new Uint8Array(memory.buffer)[0], caught].join();
              })
              .catch(e => { result = String(e); });
            """);
        engine.RunUntilIdle();
        Check.Equal("42,41,65536,41,true", engine.ToDisplayString(engine.Evaluate("result")), "JavaScript API");
        Streaming();
    }

    private static void Streaming()
    {
        byte[] module = WasmText.ToBinary("""
            (module (func (export "add") (param i32 i32) (result i32) local.get 0 local.get 1 i32.add))
            """);
        var options = new WasmJavaScriptOptions { StreamingSource = (_, _) => new Pieces(module) };
        var engine = new ScriptEngine(new ScriptEngineOptions { Configure = e => WasmJavaScript.Install(e.MainRealm, options) });
        engine.Evaluate("""
            var result = 'pending';
            WebAssembly.instantiateStreaming('add.wasm')
              .then(({ instance }) => { result = String(instance.exports.add(2, 3)); })
              .catch(e => { result = String(e); });
            """);
        engine.RunUntilIdle();
        Check.Equal("5", engine.ToDisplayString(engine.Evaluate("result")), "streaming");
    }

    private sealed class Pieces(byte[] bytes) : IWasmStreamingBody
    {
        public void Read(WasmStreamingSink sink)
        {
            foreach (byte piece in bytes)
            {
                sink.Write([piece]);
            }

            sink.Complete();
        }

        public void Cancel()
        {
        }
    }
}

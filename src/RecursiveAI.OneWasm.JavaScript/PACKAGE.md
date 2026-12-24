# OneWasm for OneEcma

The WebAssembly JavaScript API (the `WebAssembly` object) for
[OneEcma](https://github.com/recursive-ai-oss/oneecma-csharp), the JavaScript engine for .NET, on the OneWasm
engine. Pure C#, and it works under NativeAOT and trimming.

```sh
dotnet add package RecursiveAI.OneWasm.JavaScript
```

```csharp
using RecursiveAI.OneEcma;
using RecursiveAI.OneWasm.JavaScript;

var engine = new ScriptEngine(new ScriptEngineOptions
{
    Configure = e => WasmJavaScript.Install(e.MainRealm),
});

// The bytes are a module that exports add(i32, i32).
JsValue result = engine.Evaluate("""
    const bytes = new Uint8Array([
      0,97,115,109, 1,0,0,0, 1,7,1,96,2,127,127,1,127, 3,2,1,0,
      7,7,1,3,97,100,100,0,0, 10,9,1,7,0,32,0,32,1,106,11]);
    const { exports } = new WebAssembly.Instance(new WebAssembly.Module(bytes));
    exports.add(2, 3);
    """);
Console.WriteLine(engine.ToDisplayString(result)); // 5
```

OneEcma's `Fuel` and memory limits don't count what WebAssembly does; bound it with
`WasmJavaScriptOptions.Limits`. `compileStreaming`, `instantiateStreaming`, `import` of `.wasm` files, threads
and garbage-collected objects are not supported yet. This is a 0.x release: the API can still change.

[Guide, source and issues](https://github.com/recursive-ai-oss/onewasm-csharp)

MIT or Apache-2.0, at your choice. Not affiliated with or endorsed by the W3C or Ecma International.

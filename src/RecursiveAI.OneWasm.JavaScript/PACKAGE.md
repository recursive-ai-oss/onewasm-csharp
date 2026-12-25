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

`Tag`, `Exception` and `JSTag` carry exceptions between script and WebAssembly. A host can forbid compiling, as a
content security policy does, and can put off building `WebAssembly` until script reads it:

```csharp
using RecursiveAI.OneEcma;
using RecursiveAI.OneWasm.JavaScript;

var options = new WasmJavaScriptOptions
{
    DeferUntilUsed = true,                        // build WebAssembly when script first reads it
    RefuseCompile = () => "compiling is off",     // or null to allow
};
var engine = new ScriptEngine(new ScriptEngineOptions
{
    Configure = e => WasmJavaScript.Install(e.MainRealm, options),
});

JsValue result = engine.Evaluate("""
    let outcome = 'compiled';
    try { new WebAssembly.Module(new Uint8Array([0,97,115,109, 1,0,0,0])); }
    catch (e) { outcome = e.message; }
    outcome;
    """);
Console.WriteLine(engine.ToDisplayString(result)); // WebAssembly.Module: compiling is off
```

OneEcma's `Terminate`, `Interrupt`, cancellation and wall clock also stop running WebAssembly, `new
WebAssembly.Module` and `validate`; a few single steps, such as growing a very large memory, are not interrupted.
The compiling behind `WebAssembly.compile`, `instantiate` with bytes and the streaming functions stops only on
`Terminate`, or when the host cancels `WasmJavaScriptOptions.CompileCancellation`, and its promises are then never
settled. A streamed compile whose bytes have stopped coming outlives `Terminate` until its next `Write`, until
`CompileCancellation` or until the engine is collected. After an `Interrupt`, a cancelled run, the wall clock or a
spent budget the promises of background compiles settle when the engine runs again.

WebAssembly and script share one budget. A unit of work (a call, a loop turn, 64 bytes cleared or copied) is a step
of OneEcma's `Fuel`, and memories, tables, collected objects and code are charged to `MaxAllocatedBytes`; past
either, the run ends as it does for script. To bound WebAssembly on its own, set `MaxWork`, `MaxExecutionTime` or
`MaxStoreBytes` in `WasmJavaScriptOptions.Limits`. `MaxExecutionTime` does not limit compiling. Script cannot catch
the end of a run at `MaxWork` or `MaxExecutionTime`, and the .NET host gets an `OperationCanceledException`, not a
`WasmLimitException` (that is its `InnerException`).

The background compiles of one engine use at most four threads of the thread pool (one fewer than the processors
where that is less), and those of the whole process one more than that, with engines taking turns, and the bytes an
engine has waiting to be compiled are limited to twice `MaxModuleSize`, or `MaxStoreBytes` where that is less.
Dropping an engine ends its compiles too, once .NET has collected it. A host can also refuse compiles with
`RefuseCompile` or lower `MaxModuleSize`.

Collected objects reach script as objects without properties, and the compile options `builtins: ['js-string']` and
`importedStringConstants` are accepted. A host with a web platform gets `compileStreaming` and
`instantiateStreaming` by supplying `WasmJavaScriptOptions.StreamingSource`. `import` of `.wasm` files and threads
are not supported yet. Promise integration is off unless `WasmJavaScriptOptions.PromiseIntegration` is set. This is
an early release: the API can still change before 1.0.

**Speed:** version 0.1.0 was slow: in our tests of it, warmed-up programs took about 4 to 13 times as long as in
Node.js, about 5 to 40 times with WebAssembly interpreted, and 11 to 39 times in three small programs under
NativeAOT.

[Guide, source and issues](https://github.com/recursive-ai-oss/onewasm-csharp)

MIT or Apache-2.0, at your choice. Not affiliated with or endorsed by the W3C or Ecma International.

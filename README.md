# OneWasm

Under development. Nothing is published yet, and the API can still change.

A WebAssembly engine for .NET in pure C#, written from the specification: run modules inside any .NET program,
with limits on memory, call depth and work. It needs no native library, browser or JavaScript engine, and works
under NativeAOT and trimming. A second package adds the `WebAssembly` JavaScript API to
[OneEcma](https://github.com/recursive-ai-oss/oneecma-csharp), the JavaScript engine for .NET.

It is managed code throughout, so there is nothing native to ship for each platform. It interprets modules, and
hot functions are compiled to IL where .NET allows it. A work limit you set, counted at calls and loop turns,
stops a module that would run forever.

```sh
dotnet add package RecursiveAI.OneWasm              # the engine
dotnet add package RecursiveAI.OneWasm.JavaScript   # the WebAssembly object for OneEcma
```

```csharp
using RecursiveAI.OneWasm;
using RecursiveAI.OneWasm.Text;

// A module is usually a .wasm file (File.ReadAllBytes); the text format works too.
byte[] bytes = WasmText.ToBinary("""
    (module
      (func (export "add") (param i32 i32) (result i32)
        local.get 0
        local.get 1
        i32.add))
    """);

var store = new WasmStore();
WasmInstance instance = store.Instantiate(WasmModule.Compile(bytes));
int sum = instance.GetFunction("add").Invoke(2, 3)[0].AsInt32();
Console.WriteLine(sum); // 5
```

The [guide](docs/guide.md) covers host functions, memory, limits, errors and the JavaScript API.

## What it runs

- WebAssembly 1.0 and the additions of 2.0, including 128-bit vectors and relaxed vectors.
- Exception handling, including the older form that many existing modules use, and tail calls.
- Garbage-collected objects and typed function references.
- The binary format and the text format.
- In OneEcma, the `WebAssembly` object, with exceptions and collected objects that cross between script and
  WebAssembly, the JS string builtins and, if the host switches it on, JavaScript Promise Integration
  (`WebAssembly.promising` and `WebAssembly.Suspending`).
- The same results on every machine, down to the bits of a NaN.

## Not there yet

- **Compiling is partial:** functions that use vectors, exceptions, typed references or collected objects, or
  make tail calls, and very large ones are always interpreted, as are modules with several memories or 64-bit
  addresses, and everything under NativeAOT. Compute-heavy
  modules run slower than in an engine that compiles to machine code.
- **Threads:** no shared memory and no atomic instructions.
- **A memory holds less than 2 GiB.**
- **JavaScript API:** no `import` of a `.wasm` file. `compileStreaming` and `instantiateStreaming` need a host
  that supplies the response's bytes.
- WASI and the component model are not supported.

A module that uses threads or those memory features is refused when it is compiled.

## Building

Needs the .NET 10 SDK.

```sh
dotnet build OneWasm.slnx
dotnet test --solution OneWasm.slnx
```

`tools/spec-suite/fetch.sh` downloads the official test suite into the folder named by `ONEWASM_SPEC_SUITE`.

## License

[MIT](LICENSE-MIT) or [Apache-2.0](LICENSE-APACHE), at your choice.

WebAssembly is a W3C specification. This project is not affiliated with or endorsed by the W3C.

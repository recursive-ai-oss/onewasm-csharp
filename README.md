# OneWasm

An early release: the API can still change before 1.0.

A WebAssembly engine for .NET in pure C#, written from the specification: run modules inside any .NET program,
with limits on memory, call depth and work. It needs no native library, browser or JavaScript engine, and works
under NativeAOT and trimming. A second package adds the `WebAssembly` JavaScript API to
[OneEcma](https://github.com/recursive-ai-oss/oneecma-csharp), the JavaScript engine for .NET.

It is managed code throughout, so there is nothing native to ship for each platform. It interprets modules, and
hot functions are compiled to IL where .NET allows it. A work limit you set, counted at calls, loop turns and
long stretches of code, stops a module that would run forever. Compiling is not under the memory limit:
`MaxModuleSize` is what bounds it (see [Running modules you don't trust](docs/guide.md#running-modules-you-dont-trust)).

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

- WebAssembly 1.0 and the additions of 2.0, including 128-bit vectors, and the relaxed vectors of 3.0.
- Exception handling, including the older form that many existing modules use, and tail calls.
- Garbage-collected objects and typed function references.
- Several memories in a module, and 64-bit memories and tables.
- Threads from C#: shared memory and atomic instructions.
- Compiling a module while its bytes arrive.
- The binary format and the text format.
- In OneEcma, the `WebAssembly` object, with exceptions and collected objects that cross between script and
  WebAssembly, the JS string builtins and, if the host switches it on, JavaScript Promise Integration
  (`WebAssembly.promising` and `WebAssembly.Suspending`).
- The same results on every machine, down to the bits of a NaN.

## Not there yet

- **Compiling is partial:** functions that use typed references or collected objects, or
  make tail calls, and ones over 32 KiB are always interpreted, as are modules with shared memory, several
  memories or 64-bit addresses, and everything under NativeAOT. Some other large functions are interpreted too.
- **Speed:** compute-heavy modules run slower than in an engine that compiles to machine code. Version 0.1.0 was
  slow: in our tests of it, once warmed up, programs took about 4 to 13 times as long as in Node.js, and about 5 to
  40 times with WebAssembly interpreted (`InterpreterOnly`). Under NativeAOT, which always interprets, three small
  programs took 11 to 39 times as long. A first run takes longer than later ones, because .NET compiles our own
  code then. Where a program also runs JavaScript, OneEcma ran it, and its time is included.
- **Threads in script:** a module that uses shared memory or atomic instructions is refused when script compiles
  it, and no module can import a shared `WebAssembly.Memory`.
- **A memory holds less than 2 GiB.**
- **JavaScript API:** no `import` of a `.wasm` file. `compileStreaming` and `instantiateStreaming` need a host
  that supplies the response's bytes.
- WASI and the component model are not supported.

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

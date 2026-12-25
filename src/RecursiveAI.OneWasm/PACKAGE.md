# OneWasm

A WebAssembly engine for .NET in pure C#, written from the specification: run modules inside any .NET program,
with limits on memory, call depth and work. It needs no native library, browser or JavaScript engine, and works
under NativeAOT and trimming.

```sh
dotnet add package RecursiveAI.OneWasm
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

It runs WebAssembly 1.0 and 2.0 (vectors included), exception handling, tail calls, typed function references
and garbage-collected objects. Code is interpreted, and hot functions are compiled to IL where .NET allows it;
functions that use vectors, exceptions, tail calls, typed references or collected objects stay interpreted.
Threads and shared memory, 64-bit memories and multiple memories are not supported yet. This is an early
release: the API can still change before 1.0.

**Speed:** this first version is slow: in our tests warmed-up programs took about 4 to 13 times as long as in
Node.js, about 5 to 40 times with WebAssembly interpreted, and 11 to 39 times in three small programs under
NativeAOT.

The `WebAssembly` JavaScript API for OneEcma is in
[RecursiveAI.OneWasm.JavaScript](https://www.nuget.org/packages/RecursiveAI.OneWasm.JavaScript).

[Guide, source and issues](https://github.com/recursive-ai-oss/onewasm-csharp)

MIT or Apache-2.0, at your choice. Not affiliated with or endorsed by the W3C.

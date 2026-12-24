# Guide

- [Modules, stores and instances](#modules-stores-and-instances)
- [Host functions](#host-functions)
- [Memory, globals, tables and linking](#memory-globals-tables-and-linking)
- [Errors](#errors)
- [Limits and stopping](#limits-and-stopping)
- [The WebAssembly object in OneEcma](#the-webassembly-object-in-oneecma)

## Modules, stores and instances

`WasmModule.Compile` decodes and validates a binary module. A module is immutable, can be shared between
threads and instantiated many times. `CompileAsync` does the same on the thread pool, and `Validate` only says
whether compiling would succeed. A function is translated for the interpreter at its first call.

A `WasmStore` holds instances and everything they use, and the limits they run under. Use a store from one
thread at a time. Objects of different stores cannot be mixed.

`WasmStore.Instantiate` links the module's imports, creates its memories, tables and globals and runs its start
function. `WasmModule.Imports` and `Exports` list what a module needs and offers.

Call a function with `Invoke`, which returns the results in a new array, or with `Call`, which writes them into
a span you provide. A `WasmValue` carries its type: `int`, `long`, `float` and `double` convert to it
implicitly, and `AsInt32`, `AsInt64`, `AsSingle` and `AsDouble` read it back.

## Host functions

A module can only reach what you import into it. This one reads a string from the module's memory:

```csharp
using System.Text;
using RecursiveAI.OneWasm;
using RecursiveAI.OneWasm.Text;

byte[] bytes = WasmText.ToBinary("""
    (module
      (import "env" "log" (func $log (param i32 i32)))
      (memory (export "memory") 1)
      (data (i32.const 8) "hello")
      (func (export "run")
        i32.const 8
        i32.const 5
        call $log))
    """);

var store = new WasmStore();
WasmFunction log = store.CreateFunction(
    new WasmFunctionType([WasmValueType.I32, WasmValueType.I32], []),
    (caller, arguments, results) =>
    {
        // The module chooses both numbers: out of range, GetString throws, and the exception reaches your caller.
        byte[] memory = caller.Instance!.GetMemory("memory").Buffer;
        Console.WriteLine(Encoding.UTF8.GetString(memory, arguments[0].AsInt32(), arguments[1].AsInt32())); // hello
    });

WasmImports imports = new WasmImports().Add("env", "log", log);
store.Instantiate(WasmModule.Compile(bytes), imports).GetFunction("run").Invoke();
```

For simple signatures, pass a delegate with up to four parameters:

```csharp
var store = new WasmStore();
WasmFunction multiply = store.CreateFunction((int a, int b) => a * b);
Console.WriteLine(multiply.Invoke(6, 7)[0].AsInt32()); // 42
```

The delegate types may be `int`, `long`, `float`, `double`, `Vector128<byte>`, `WasmFunction` (`funcref`) and
`object` (`externref`).

A host function may call back into the same store. An exception it throws passes through the running
WebAssembly unchanged; WebAssembly cannot catch it. To raise a WebAssembly exception, which it can catch, throw
a `WasmThrownException` for a tag of the store.

## Memory, globals, tables and linking

An instance's exports are reached with `GetFunction`, `GetMemory`, `GetGlobal`, `GetTable` and `GetTag`.
`WasmMemory.Buffer` is the memory itself, not a copy. Growing a memory replaces the array, so read `Buffer`
again after any call into WebAssembly.

`WasmStore.CreateMemory`, `CreateGlobal`, `CreateTable` and `CreateTag` make objects to import. To link one
module to another, pass the first instance's exports: `new WasmImports().AddInstance("name", instance)`.

## Errors

A module that is wrong or misbehaves ends in a `WasmException`:

| Exception | Means |
|---|---|
| `WasmCompileException` | The module is malformed or invalid, or uses a feature that isn't supported. `Offset` says where. |
| `WasmLinkException` | An import is missing or has the wrong type. |
| `WasmTrapException` | Execution trapped. `Kind` says why. |
| `WasmLimitException` | A limit stopped compiling or running. `Kind` says which. |
| `WasmThrownException` | A WebAssembly exception was not caught. It has the `Tag` and `Values`. |

Misusing the API, such as passing arguments of the wrong type, throws the usual .NET exceptions.

## Limits and stopping

`WasmLimits` bounds both loading and running; its documentation lists every limit and default. Give the same
limits to `Compile` and to the store:

```csharp
using RecursiveAI.OneWasm;
using RecursiveAI.OneWasm.Text;

byte[] bytes = WasmText.ToBinary("""(module (func (export "spin") (loop br 0)))""");

WasmLimits limits = WasmLimits.Default with
{
    MaxStoreBytes = 64 << 20,                     // memories, tables, stacks and code
    MaxCallDepth = 2_000,
    MaxWork = 1_000_000,                          // counted at calls and loop turns
    MaxExecutionTime = TimeSpan.FromSeconds(10),  // for each call from the host
};

var store = new WasmStore(limits);
WasmInstance instance = store.Instantiate(WasmModule.Compile(bytes, limits));
try
{
    instance.GetFunction("spin").Invoke();
}
catch (WasmLimitException e)
{
    Console.WriteLine(e.Kind); // Work
}
```

`MaxWork` is the budget of the whole store; set `store.RemainingWork` to give it a new one.
`store.Terminate()`, from any thread, stops running code for good. To stop code and keep the store, set
`store.Checkpoint` and throw from it.

Limits bound what a module can use; they are no substitute for process isolation where a host needs it.

## The WebAssembly object in OneEcma

The `RecursiveAI.OneWasm.JavaScript` package defines `WebAssembly` in a realm. Installing it from
`ScriptEngineOptions.Configure` keeps recorded runs replayable:

```csharp
using RecursiveAI.OneEcma;
using RecursiveAI.OneWasm;
using RecursiveAI.OneWasm.JavaScript;

var options = new WasmJavaScriptOptions { Limits = WasmLimits.Default with { MaxStoreBytes = 64 << 20 } };
var engine = new ScriptEngine(new ScriptEngineOptions
{
    Configure = e => WasmJavaScript.Install(e.MainRealm, options),
});

// The bytes are a module that exports add(i32, i32). Compiling from bytes runs on the thread pool.
engine.Evaluate("""
    const bytes = new Uint8Array([
      0,97,115,109, 1,0,0,0, 1,7,1,96,2,127,127,1,127, 3,2,1,0,
      7,7,1,3,97,100,100,0,0, 10,9,1,7,0,32,0,32,1,106,11]);
    var sum;
    WebAssembly.instantiate(bytes).then(({ instance }) => { sum = instance.exports.add(2, 3); });
    """);
engine.RunUntilIdle(); // runs the compile's completion and the promise reactions
Console.WriteLine(engine.ToDisplayString(engine.Evaluate("sum"))); // 5
```

- All realms of one engine share one store, with the limits of the first `Install`.
- OneEcma's `Terminate`, `Interrupt`, cancellation and wall clock also stop running WebAssembly.
- OneEcma's `Fuel` and memory limits don't count what WebAssembly does; bound it with
  `WasmJavaScriptOptions.Limits`.
- A host with its own event loop delivers compile promises through `WasmJavaScriptOptions.TaskBridge`.
- Not there yet: `compileStreaming`, `instantiateStreaming`, `import` of `.wasm` files and
  `Memory.prototype.toResizableBuffer`.
- Recursion that alternates between script and WebAssembly very deeply can end the run with an error that script
  cannot catch.

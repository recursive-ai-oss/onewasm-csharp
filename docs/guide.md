# Guide

- [Modules, stores and instances](#modules-stores-and-instances)
- [Host functions](#host-functions)
- [Memory, globals, tables and linking](#memory-globals-tables-and-linking)
- [Errors](#errors)
- [Limits and stopping](#limits-and-stopping)
- [Running modules you don't trust](#running-modules-you-dont-trust)
- [The WebAssembly object in OneEcma](#the-webassembly-object-in-oneecma)

## Modules, stores and instances

`WasmModule.Compile` decodes and validates a binary module. A module is immutable, can be shared between
threads and instantiated many times. `CompileAsync` does the same on the thread pool, and `Validate` only says
whether compiling would succeed. A function is translated for the interpreter at its first call.

A module can also be compiled while it arrives: `CompileAsync` takes a `Stream` or an async sequence of pieces,
and `WasmStreamingCompiler` takes the pieces as you have them (`Append`, then `FinishAsync`). Function bodies
are validated on the thread pool as they become whole, so a large module is ready soon after its last byte.
The module and the errors are those of `Compile`.

Hot functions and loops are also compiled to IL, on a background thread, where .NET allows it (not under NativeAOT).
Results, traps, limits and work counts are the same either way. `WasmStore.ExecutionMode` chooses: `Auto` (the
default) as described, `InterpreterOnly`, or `Eager`, which compiles each function at its first call and so starts
slowly. Functions that use typed references or collected objects, or make tail calls, and ones over 32 KiB are always
interpreted, as are modules with shared memory, several memories or 64-bit addresses. So are functions with vector
instructions on a processor where .NET has no hardware support for them. Some other large functions are interpreted
too: on .NET 10 (x64 and Arm64), one too large for the .NET compiler to optimise may still be compiled if it calls
often. Compiled code has an allowance of its own,
an eighth of `MaxStoreBytes` on top of it; a store with no room there goes on interpreting. In OneEcma,
`WasmJavaScriptOptions.ExecutionMode` is the same choice.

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

Values of other reference types, such as a module's typed function references and its structures and arrays,
are made with `WasmValue.FromReference` and read with `AsReference`, using a `WasmValueType` taken from the
module's imports or exports. Structures and arrays are opaque to the host.

A host function may call back into the same store. An exception it throws passes through the running
WebAssembly unchanged; WebAssembly cannot catch it. To raise a WebAssembly exception, which it can catch, throw
a `WasmThrownException` for a tag of the store.

## Memory, globals, tables and linking

An instance's exports are reached with `GetFunction`, `GetMemory`, `GetGlobal`, `GetTable` and `GetTag`.
`WasmMemory.Span` and `Buffer` are the memory itself, not a copy. Growing a memory can replace its array, so take
them again after any call into WebAssembly. A memory that has grown may be given room to grow into, so that later
growths need no copy. `Buffer` is an array of exactly the memory's size: reading it after such a growth moves the
memory to one, which copies it. Use `Span` where a span is enough.

A memory type with `Shared` set makes a shared memory, for modules with atomic instructions (the threads
proposal). Give its `WasmMemory.Shared` to another store's `ImportMemory` to use it from another thread. Read it
through `Span`, as `Buffer` throws for it. `WasmStore.CanWait` says whether a wait may block the thread.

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
    MaxStoreBytes = 64 << 20,                     // memories, tables, stacks, objects and code
    MaxCallDepth = 2_000,
    MaxWork = 1_000_000,                          // calls, loop turns and long stretches of code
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

## Running modules you don't trust

The defaults are meant for programs that trust their modules, or come close to what browsers allow. A module is
checked, its memory accesses are bounded and a limit ends it with a `WasmLimitException`, but the defaults are
generous:

| Limit | Default |
|---|---|
| `MaxModuleSize` | 256 MiB |
| `MaxStoreBytes` | 2 GiB, plus an eighth of it for compiled code |
| `MaxTableElements` | 10,000,000 |
| `MaxCallDepth` | 20,000 |
| `MaxWork` | no bound |
| `MaxExecutionTime` | no bound |

What they do not bound:

- **Time.** An endless loop runs for ever unless you set a limit or call `store.Terminate()`.
- **Work and time are looked at between steps.** A call and a loop turn count as a unit of work, and so does every
  further hundred or so instructions; bulk operations, and calls with many locals, parameters or results, count
  more. The clock is read every 1,000 units, and `Terminate` takes effect at the next unit. Some single steps are
  not interrupted and can run well past a time limit: making the new array for a very large memory, which can take
  a second or more near 2 GiB, instantiating a module with very many tables, globals or segments, or a host function
  of your own.
- **Compiling.** `WasmModule.Compile` is under no store's limit: neither `MaxExecutionTime` nor a store's
  `Terminate` stops it. `MaxStoreBytes` does not cover the memory it uses: a 250 MB module of tiny sections took the
  process past 5 GB with that limit at 64 MiB. `MaxModuleSize` is what bounds it. A module can keep up to about 50
  times its size in memory, and some instructions take seconds for each megabyte to check. Pass a
  `CancellationToken` to `CompileAsync` to give up on a module.
- **Compiling in the background.** All background compiles of the process (`WebAssembly.compile`, `instantiate` with
  bytes, the streaming functions, `CompileAsync` and `WasmStreamingCompiler`) together use at most four threads of
  the thread pool for one engine's, one fewer than the processors where that is less, and at least one; one thread more
  serves only an engine that has none. Engines take turns, so one with a long queue, or with a module that is slow to
  check, delays another's compile by little; all C# callers together count as one more engine. An engine's compiles,
  and those of C#, are worked on oldest first, so that they finish one after another, except that a module of 64 KiB
  or less goes ahead of the larger ones asked for shortly before it (up to 255 compiles back). How long a queue gets is not bounded in time: script can keep those threads busy for long.
- **Bytes waiting to be compiled.** Those of an engine's unfinished compiles are limited to twice `MaxModuleSize`, or
  `MaxStoreBytes` where that is less. A call that would pass the limit is refused with a `CompileError`; a single
  module is never refused for it. Each engine, a worker's too, has its own limit, and C# callers have none.
- **What ends a background compile.** For script's: OneEcma's `Terminate`,
  `WasmJavaScriptOptions.CompileCancellation`, and dropping the engine, once .NET has collected it. In C#, the
  cancellation token or `WasmStreamingCompiler.Cancel`.
- **The process.** `MaxStoreBytes` counts what a store holds. Garbage not yet collected, modules a C# host
  compiles, translation in progress and the address space reserved for shared memories
  (`MaxSharedMemoryReserve`) come on top, so the process can use several times as much.

For modules from strangers:

- set `MaxExecutionTime`, and call `Terminate` from a timer as a second bound;
- lower both `MaxModuleSize` and `MaxStoreBytes` to what your modules need: 16 MiB and 64 MiB, say;
- run under a memory limit for the process: a container's, or .NET's `DOTNET_GCHeapHardLimit`;
- under a .NET heap limit, keep `MaxStoreBytes` well below it. A module can still end in a plain
  `OutOfMemoryException` instead of a `WasmLimitException`, so catch that one too;
- in OneEcma, refuse or count compiles with `RefuseCompile`, cancel `CompileCancellation` when a page or worker
  goes away, and call `Terminate` when you are done with an engine;
- in OneEcma, set the engine's wall clock as well: it has none by default, and it stops compiling, which
  `MaxExecutionTime` does not. It counts from the creation of the engine: to bound one call, use
  `MaxExecutionTime`, or give the call its own wall clock with `ScriptEngine.RunWithBudget`.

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

Script gets the namespace of the WebAssembly JavaScript API: `Module`, `Instance`, `Memory`, `Table`, `Global`,
`Tag`, `Exception`, `JSTag`, the three error types, `validate`, `compile` and `instantiate`, and the streaming
forms when the host supplies a source (below).

### Exceptions

An exception a module throws and does not catch reaches script as a `WebAssembly.Exception`. A module catches
what script throws with a handler for `WebAssembly.JSTag`, or with `catch_all`.

```csharp
using RecursiveAI.OneEcma;
using RecursiveAI.OneWasm.JavaScript;

var engine = new ScriptEngine(new ScriptEngineOptions
{
    Configure = e => WasmJavaScript.Install(e.MainRealm),
});

// The module imports the tag env.tag (param i32) and exports fail(), which throws it with 42.
JsValue result = engine.Evaluate("""
    const bytes = new Uint8Array([
      0,97,115,109, 1,0,0,0, 1,8,2,96,1,127,0,96,0,0, 2,12,1,3,101,110,118,3,116,97,103,4,0,0,
      3,2,1,1, 7,8,1,4,102,97,105,108,0,0, 10,8,1,6,0,65,42,8,0,11]);
    const tag = new WebAssembly.Tag({ parameters: ['i32'] });
    const { exports } = new WebAssembly.Instance(new WebAssembly.Module(bytes), { env: { tag } });
    let caught;
    try { exports.fail(); } catch (e) { caught = e.is(tag) && e.getArg(tag, 0); }
    caught;
    """);
Console.WriteLine(engine.ToDisplayString(result)); // 42
```

### Objects and strings

Structures and arrays reach script as objects without properties or a prototype, the same object each time;
small integers cross as `i31` values. The compile options `builtins: ['js-string']` and
`importedStringConstants` are accepted by `validate`, `compile`, `instantiate`, the streaming forms and
`new WebAssembly.Module`.

### Streaming

`compileStreaming` and `instantiateStreaming` belong to the web platform, so they exist only when the host gives
a `StreamingSource`. It is called with what script passed, once any promise has been followed, and checks it: in a
browser, that it is a `Response` of type `application/wasm` which script may read, with an ok status and an unused
body. It returns the body, which is read only after `RefuseCompile` has allowed it, and which pushes each piece
into the sink as it arrives. The module is compiled meanwhile.

In this example the "response" is just a name, and the body is already in memory:

```csharp
sealed class BytesBody(byte[] bytes) : IWasmStreamingBody
{
    public void Read(WasmStreamingSink sink)
    {
        sink.Write(bytes); // once for every piece that arrives
        sink.Complete();   // or sink.Fail(reason)
    }

    public void Cancel()
    {
        // Stop reading: no more bytes are wanted.
    }
}
```

```csharp
using RecursiveAI.OneEcma;
using RecursiveAI.OneWasm.JavaScript;
using RecursiveAI.OneWasm.Text;

byte[] add = WasmText.ToBinary("""
    (module (func (export "add") (param i32 i32) (result i32) local.get 0 local.get 1 i32.add))
    """);
var options = new WasmJavaScriptOptions
{
    StreamingSource = (realm, response) => response.IsString && response.AsString == "add.wasm"
        ? new BytesBody(add)
        : throw realm.NewException("TypeError", "not a response"),
};
var engine = new ScriptEngine(new ScriptEngineOptions
{
    Configure = e => WasmJavaScript.Install(e.MainRealm, options),
});

engine.Evaluate("""
    var sum;
    WebAssembly.instantiateStreaming('add.wasm').then(({ instance }) => { sum = instance.exports.add(2, 3); });
    """);
engine.RunUntilIdle();
Console.WriteLine(engine.ToDisplayString(engine.Evaluate("sum"))); // 5
```

Call the sink on the engine's thread. It copies each piece and charges it to the engine's allocation limit. A
host that reads from its event loop keeps the loop alive until it calls `Complete` or `Fail`. `Cancel` is called
when compiling is refused, when the module is larger than `WasmLimits.MaxModuleSize`, and when the engine stops
the page's work during a `Write`. A host whose runs are replayed calls the sink from a host member or a function
made with `runAgainInReplay`, and hands over the same bytes.

### Promise integration

Off by default; set `WasmJavaScriptOptions.PromiseIntegration`. Scripts that find the feature use it, and a large
program, such as a language interpreter, can then run markedly slower than without it (see the first point below).

`new WebAssembly.Suspending(f)` marks a function given to an import: when WebAssembly calls it, the call pauses
until what `f` returned has settled. `WebAssembly.promising(export)` gives a function that may pause in this way
and returns a promise of the export's results. A rejection is thrown in the WebAssembly that called the import.
A suspending function that is reached without a promising one, or with script between them, throws
`WebAssembly.SuspendError`. The host runs the promise reactions as it does for any script.

- Only interpreted code can pause. Under a promising function, a function that calls through a table or a
  reference, calls an export of WebAssembly it imports or a suspending import, or calls a function that does, is
  therefore interpreted and runs several times slower. The others are compiled as usual. Calls the host makes
  meanwhile are not affected.
- A paused call is charged to `WasmLimits.MaxStoreBytes` until it goes on, or until nothing can reach it because
  its promise can no longer settle.
- `MaxCallDepth` and `MaxWork` count a call's depth and work across its pauses. `MaxExecutionTime` starts again
  each time a call goes on, and time spent paused does not count.

### Sending a module to another engine

A host's `postMessage(module)` needs no second compile. `WasmJavaScript.GetModule` takes what there is to send of
a `WebAssembly.Module` object, and `WasmJavaScript.NewModule` makes a `Module` of it in another engine, on that
engine's thread. The `WasmModulePayload` in between is immutable and safe to pass between threads, and holds
nothing of the sender, which may go away.

The receiver behaves as the sender does, compile options included. It refuses a module it could not have compiled
itself (stricter `WasmLimits`, or a feature its realm does not offer), is charged the module's size against its
allocation limit, and is not asked through `RefuseCompile`. Like a module compiled there, it counts against
`WasmLimits.MaxStoreBytes` for as long as it is kept, once however often it arrives.

### Refusing to compile

`RefuseCompile` lets the host forbid script from compiling, for a content security policy for instance. It is
asked before `new WebAssembly.Module`, `compile` and `instantiate` with bytes; a message refuses with a
`CompileError` carrying it, and null allows. The streaming forms ask after the source has accepted a response and
before its body is read, and cancel the body of one refused. `validate` and instantiating an existing `Module` are not asked
about. To keep recorded runs replayable, give the same answers in the replay.

```csharp
using RecursiveAI.OneEcma;
using RecursiveAI.OneWasm.JavaScript;

var options = new WasmJavaScriptOptions { RefuseCompile = () => "this page may not compile WebAssembly" };
var engine = new ScriptEngine(new ScriptEngineOptions
{
    Configure = e => WasmJavaScript.Install(e.MainRealm, options),
});

// The bytes are an empty module.
JsValue result = engine.Evaluate("""
    let outcome = 'compiled';
    try { new WebAssembly.Module(new Uint8Array([0,97,115,109, 1,0,0,0])); }
    catch (e) { outcome = `${e.name}: ${e.message}`; }
    outcome;
    """);
Console.WriteLine(engine.ToDisplayString(result)); // CompileError: WebAssembly.Module: this page may not compile WebAssembly
```

### Building the namespace at first use

With `DeferUntilUsed`, a realm whose script never reads `WebAssembly` pays for little more than one property.
Until the first read or write that property is a configurable accessor, which script can tell from the data
property it becomes. The first use is billed to the running script's limits.

```csharp
using RecursiveAI.OneEcma;
using RecursiveAI.OneWasm.JavaScript;

var options = new WasmJavaScriptOptions { DeferUntilUsed = true };
var engine = new ScriptEngine(new ScriptEngineOptions
{
    Configure = e => WasmJavaScript.Install(e.MainRealm, options),
});

JsValue result = engine.Evaluate("""
    const property = () => Object.getOwnPropertyDescriptor(globalThis, 'WebAssembly');
    const before = typeof property().get;   // an accessor stands in for the namespace
    WebAssembly;                            // the first read builds it
    `${before}, then ${typeof property().value}`;
    """);
Console.WriteLine(engine.ToDisplayString(result)); // function, then object
```

### Good to know

- All realms of one engine share one store, with the limits and execution mode of the first `Install`.
- A `WebAssembly.Module` that is kept counts against `MaxStoreBytes`; past it, compiling fails with a
  `CompileError`.
- OneEcma's `Terminate`, `Interrupt`, cancellation and wall clock also stop running WebAssembly, `new
  WebAssembly.Module` and `validate`. Running code notices within 100,000 units of work,
  and compiling about every million instructions and values it checks, so a run goes past them by as long as that
  takes: up to about a second for code that keeps missing the processor's cache, more on a slow or busy machine.
  The single steps named under [Running modules you don't trust](#running-modules-you-dont-trust) can take longer.
- `compile`, `instantiate` with bytes and the streaming functions compile on the thread pool, within the bounds
  under [Running modules you don't trust](#running-modules-you-dont-trust). `Terminate` ends them, also while the
  engine is idle, and their promises are never settled. A streamed compile whose bytes have stopped coming does not
  notice it: it ends at its next `Write`, which cancels the body, when the host cancels `CompileCancellation`, or
  when the engine is collected.
  A stop that ends only the current run leaves them alone: an `Interrupt`, a cancelled `RunUntilIdle` or evaluation,
  the wall clock, or a spent budget. Their promises settle when the engine runs again.
- When a page or worker goes away and its engine runs on, cancel `WasmJavaScriptOptions.CompileCancellation`: its
  background compiles stop, and their promises are never settled.
- WebAssembly counts against the budget of the script that runs it. A unit of work (a call, a loop turn, 64 bytes
  cleared or copied) is a step of `Fuel`, and memories, tables, collected objects and code are charged to
  `MaxAllocatedBytes`. Past either, the run ends as it does for script, and script cannot catch it. Every look for
  a stop costs 4,096 steps more: one every 100,000 units of work, and about every million instructions and values
  that compiling checks. A small `Fuel` budget has to allow for this: running code gets about 4% less work out of
  it, and a look ends the run when fewer than 4,096 steps are left, so leave some thousands of steps over what the
  work needs. `WasmJavaScriptOptions.Limits` bounds WebAssembly as well. `MaxExecutionTime` does not
  limit compiling.
- With OneEcma's default limits, what WebAssembly allocates and does therefore counts towards the engine's lifetime
  limits too: a host with long-running pages should set `MaxAllocatedBytes` and `Fuel` itself.
- As for script's own objects, what `MaxAllocatedBytes` counts is what was asked for: memory the garbage collector
  takes back is not subtracted. `MaxStoreBytes` bounds what is held at once.
- A recorded run that a stop ended replays. Where a wall clock or a cancellation ran out while the event loop only
  waited for a compile, the replay ends without the limit. After an `Interrupt` or a budget's wall clock the
  engine stays usable, but a later use of `WebAssembly` leaves the recording not replayable if the stop ended
  running WebAssembly: a replay does not run what was cut short, so it lacks what that code wrote.
- Script cannot catch the end of a run at `MaxWork` or `MaxExecutionTime`, and the .NET host gets an
  `OperationCanceledException`, not a `WasmLimitException` (that is its `InnerException`).
- A host with its own event loop delivers compile promises through `WasmJavaScriptOptions.TaskBridge`.
- Not there yet: `import` of `.wasm` files, threads (a module that uses them is refused, and none can import a
  shared `Memory`) and `Memory.prototype.toResizableBuffer`.
- Recursion that alternates between script and WebAssembly very deeply can end the run with an error that script
  cannot catch.

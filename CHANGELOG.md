# Changelog

All notable changes are listed here. The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/) and versions follow [Semantic Versioning](https://semver.org/). Before 1.0, a minor version may change the API.

## [Unreleased]

### Added

- Threads in the C# API: shared memories (`WasmSharedMemory`), atomic instructions, wait and notify (`WasmStore.CanWait`), bounded by `WasmLimits.MaxSharedMemoryReserve`. Script cannot compile modules that use them yet.
- Several memories per module and 64-bit memories and tables, interpreted; in JavaScript, 64-bit ones take BigInts.
- Compiling a module while its bytes arrive (`WasmStreamingCompiler`, and `WasmModule.CompileAsync` over a stream or pieces), and `compileStreaming` and `instantiateStreaming` for a host that supplies `WasmJavaScriptOptions.StreamingSource`.
- `WasmJavaScriptOptions.CompileCancellation`, which a host cancels when a page or worker goes away: what it still compiles stops, and its promises stay unsettled.
- `WasmJavaScript.GetModule` and `NewModule` send a `WebAssembly.Module` to another engine without compiling it again, as `postMessage` to a worker does.
- JavaScript Promise Integration: `new WebAssembly.Suspending`, `WebAssembly.promising` and `WebAssembly.SuspendError`, when `WasmJavaScriptOptions.PromiseIntegration` is set (off by default). Under a promising function, code that could be on the stack when it pauses is interpreted. A paused call is charged to `WasmLimits.MaxStoreBytes` until it goes on or nothing can reach it.

### Changed

- `memory.grow` usually takes no copy: a memory that keeps growing is given room to grow into, up to an eighth of its size and 64 MiB, less or none near `WasmLimits.MaxStoreBytes` or a limit on the .NET heap, and charged like the memory. `WasmMemory.Buffer` is still exactly the memory's size, and copies it out of such an array when read; `Span` does not.
- A large growth looks for a stop as it copies, and calls `WasmStore.Checkpoint`; if that throws, the memory is left as it was.
- Compiled code runs faster where it calls deeply or is entered often: looking for spare stack no longer clears it.
- An engine's background compiles finish one after another, oldest first, with a small module going ahead of the large ones asked for shortly before it.
- Background compiles of the whole process share at most five threads, four for any one engine, and the bytes an engine has waiting to be compiled are limited.
- In OneEcma, WebAssembly's work and memory count against the script's own budget (`Fuel` and `MaxAllocatedBytes`),
  and reaching either ends the run. Needs OneEcma 1.7.0.
- A run that OneEcma's `Terminate`, `Interrupt`, cancellation or wall clock stops in WebAssembly replays. Of these
  only `Terminate` ends background compiles; after the others their promises settle when the engine runs again.
- Calls that alternate between compiled and interpreted functions more than 8 deep no longer leave everything further in interpreted. Programs such as Python, whose main loop is too large to compile, start much faster.
- Compiled code takes less IL for a call to a function that is not compiled yet or is reached through the store (about a fifth less at each call), so it takes less of the compiled code allowance.
- `new WebAssembly.Memory` with `shared: true` needs a `maximum` and has a `SharedArrayBuffer` as its buffer, instead of being an ordinary memory. It cannot grow, and no module can import it yet.
- A wait that lasts uses up `WasmLimits.MaxWork`, a unit for every microsecond, counted in slices of 20 ms.
- The compiled modules that script keeps count against `WasmLimits.MaxStoreBytes`.
- Functions that use vector instructions or exception handling are compiled to IL too, instead of always being interpreted.
- Compiled functions call each other directly, and compiled loops keep their values in registers.
- A module may have at most 1,000,000 custom sections.
- On .NET 10 (x64 and Arm64), functions too large for the .NET compiler to optimise are now compiled where their size had kept them interpreted, if they call often; ones that mostly work on memory run faster interpreted and stay so.

### Fixed

- `WasmLimits.MaxExecutionTime` ends loops with long bodies on time.
- While code runs, `WasmStore.Checkpoint` is called the same number of times, at the same work, in every execution mode.
- A `br_table` over labels with many values no longer takes long to validate.
- Instantiating a module with very many types, functions, tags or exports can be stopped.

## [0.1.0] - 2026-12-25

First release.

### Added

- **`RecursiveAI.OneWasm`**, a WebAssembly engine in pure C# with no dependencies: WebAssembly 1.0 and 2.0 (vectors included), the relaxed vectors of 3.0, exception handling in both forms, tail calls, typed function references and garbage-collected objects, in an interpreter, with hot functions compiled to IL where .NET allows it (`WasmStore.ExecutionMode`); the binary and text formats; a C# API for imports, exports, host functions and memory; limits on module size, call depth, memory, work (counted at calls, loop turns and long stretches of code) and time.
- **`RecursiveAI.OneWasm.JavaScript`**, the `WebAssembly` JavaScript API for OneEcma, including `Tag`, `Exception` and `JSTag`. `WasmJavaScriptOptions` sets the limits, the execution mode and how compile promises are delivered; `RefuseCompile` lets the host forbid compiling and `DeferUntilUsed` builds the namespace at first use. Collected objects and typed references cross between script and WebAssembly, and the JS string builtins and imported string constants are supported.

Not in this release: threads and shared memory, multiple memories, 64-bit memories, streaming compilation, promise integration and `import` of `.wasm` files.

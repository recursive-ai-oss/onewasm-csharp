# Changelog

All notable changes are listed here. The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/) and versions follow [Semantic Versioning](https://semver.org/). Before 1.0, a minor version may change the API.

## [Unreleased]

### Added

- `WasmJavaScript.GetModule` and `NewModule` send a `WebAssembly.Module` to another engine without compiling it again, as `postMessage` to a worker does.
- JavaScript Promise Integration: `new WebAssembly.Suspending`, `WebAssembly.promising` and `WebAssembly.SuspendError`, when `WasmJavaScriptOptions.PromiseIntegration` is set (off by default). Under a promising function, code that could be on the stack when it pauses is interpreted. A paused call is charged to `WasmLimits.MaxStoreBytes` until it goes on or nothing can reach it.

### Changed

- In OneEcma, WebAssembly's work and memory count against the script's own budget (`Fuel` and `MaxAllocatedBytes`),
  and reaching either ends the run. Needs OneEcma 1.7.0.
- `new WebAssembly.Memory` with `shared: true` needs a `maximum` and has a `SharedArrayBuffer` as its buffer, instead of being an ordinary memory. It cannot grow, and no module can import it yet.
- A wait that lasts uses up `WasmLimits.MaxWork`, a unit for every microsecond, counted in slices of 20 ms.
- The compiled modules that script keeps count against `WasmLimits.MaxStoreBytes`.

### Fixed

- `WasmLimits.MaxExecutionTime` ends loops with long bodies on time.
- `WasmStore.Checkpoint` is called the same number of times, at the same work, in every execution mode.
- A `br_table` over labels with many values no longer takes long to validate.

## [0.1.0]

First release.

### Added

- **`RecursiveAI.OneWasm`**, a WebAssembly engine in pure C# with no dependencies: WebAssembly 1.0 and 2.0 (vectors and relaxed vectors included), exception handling in both forms, tail calls, several memories per module and 64-bit memories and tables, in an interpreter, with hot functions compiled to IL where .NET allows it (`WasmStore.ExecutionMode`); the binary and text formats; a C# API for imports, exports, host functions and memory; limits on module size, call depth, memory, work and time.
- **`RecursiveAI.OneWasm.JavaScript`**, the `WebAssembly` JavaScript API for OneEcma, including `Tag`, `Exception`, `JSTag` and 64-bit memories and tables, whose numbers are BigInts. `WasmJavaScriptOptions` sets the limits, the execution mode and how compile promises are delivered; `RefuseCompile` lets the host forbid compiling and `DeferUntilUsed` builds the namespace at first use.
- Compiling a module while its bytes arrive (`WasmStreamingCompiler`, and `WasmModule.CompileAsync` over a stream or pieces), and `compileStreaming` and `instantiateStreaming` for a host that supplies `WasmJavaScriptOptions.StreamingSource`.
- Garbage-collected objects and typed references in the engine and across the JavaScript API, and the JS string builtins and imported string constants.

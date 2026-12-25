# Changelog

All notable changes are listed here. The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/) and versions follow [Semantic Versioning](https://semver.org/). Before 1.0, a minor version may change the API.

## [0.1.0] - 2026-12-25

First release.

### Added

- **`RecursiveAI.OneWasm`**, a WebAssembly engine in pure C# with no dependencies: WebAssembly 1.0 and 2.0 (vectors included), the relaxed vectors of 3.0, exception handling in both forms, tail calls, typed function references and garbage-collected objects, in an interpreter, with hot functions compiled to IL where .NET allows it (`WasmStore.ExecutionMode`); the binary and text formats; a C# API for imports, exports, host functions and memory; limits on module size, call depth, memory, work (counted at calls, loop turns and long stretches of code) and time.
- **`RecursiveAI.OneWasm.JavaScript`**, the `WebAssembly` JavaScript API for OneEcma, including `Tag`, `Exception` and `JSTag`. `WasmJavaScriptOptions` sets the limits, the execution mode and how compile promises are delivered; `RefuseCompile` lets the host forbid compiling and `DeferUntilUsed` builds the namespace at first use. Collected objects and typed references cross between script and WebAssembly, and the JS string builtins and imported string constants are supported.

Not in this release: threads and shared memory, multiple memories, 64-bit memories, streaming compilation, promise integration and `import` of `.wasm` files.

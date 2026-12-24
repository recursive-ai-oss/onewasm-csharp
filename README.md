# OneWasm

Under development. Nothing is published yet, and the API can still change.

A WebAssembly engine for .NET in pure C#, written from the specification: run WebAssembly modules inside any
.NET program, with limits on memory, call depth and work, without native libraries, a browser or a JavaScript
engine. A second package adds the `WebAssembly` JavaScript API to
[OneEcma](https://github.com/recursive-ai-oss/oneecma-csharp).

It does not run modules yet: the public API is in place and the engine behind it is being written.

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

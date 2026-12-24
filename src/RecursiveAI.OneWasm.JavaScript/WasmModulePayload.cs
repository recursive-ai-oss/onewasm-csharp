namespace RecursiveAI.OneWasm.JavaScript;

/// <summary>
/// A <c>WebAssembly.Module</c> on its way to another realm or engine, as <c>postMessage</c> sends one to a worker:
/// the compiled module and what its compile options decided. Take one with <see cref="WasmJavaScript.GetModule"/>
/// and make a <c>Module</c> of it with <see cref="WasmJavaScript.NewModule"/>.
/// <para>
/// It is immutable, may be used from any thread and any number of times, and holds nothing of the engine or realm
/// it was taken from. It keeps the module in memory.
/// </para>
/// </summary>
public sealed class WasmModulePayload
{
    internal WasmModulePayload(WasmModule module, CompileOptions options)
    {
        Module = module;
        Options = options;
    }

    internal WasmModule Module { get; }

    internal CompileOptions Options { get; }
}

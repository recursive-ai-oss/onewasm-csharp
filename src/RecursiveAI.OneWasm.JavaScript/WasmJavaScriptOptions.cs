using RecursiveAI.OneEcma;

namespace RecursiveAI.OneWasm.JavaScript;

/// <summary>
/// Turns work running off the engine's thread into a promise, for a host with its own event loop.
/// </summary>
/// <param name="realm">The realm the promise belongs to.</param>
/// <param name="start">Starts the work. The task does not fail for a bad module.</param>
/// <param name="complete">
/// To be called once, on the engine's thread, with the task's result; it returns the value to fulfil the promise
/// with, or throws <see cref="JsException"/> with the reason to reject it.
/// </param>
/// <returns>The promise.</returns>
public delegate JsValue WasmTaskBridge(JsRealm realm, Func<Task<object>> start, Func<object, JsValue> complete);

/// <summary>Settings of <see cref="WasmJavaScript.Install"/>.</summary>
public sealed record WasmJavaScriptOptions
{
    /// <summary>Bounds on modules and on what they use while running. Default <see cref="WasmLimits.Default"/>.</summary>
    public WasmLimits Limits { get; init; } = WasmLimits.Default;

    /// <summary>
    /// How WebAssembly code is run, as <see cref="WasmStore.ExecutionMode"/>: every choice gives the same results
    /// and differs in speed. Default <see cref="WasmExecutionMode.Auto"/>. Like <see cref="Limits"/>, it is that
    /// of the first call for the realm's engine.
    /// </summary>
    public WasmExecutionMode ExecutionMode { get; init; } = WasmExecutionMode.Auto;

    /// <summary>
    /// How compile promises are delivered. Default null: the engine's own host tasks, which the host pumps with
    /// <see cref="ScriptEngine.RunHostCompletions"/> or <see cref="ScriptEngine.RunUntilIdle"/>.
    /// </summary>
    public WasmTaskBridge? TaskBridge { get; init; }
}

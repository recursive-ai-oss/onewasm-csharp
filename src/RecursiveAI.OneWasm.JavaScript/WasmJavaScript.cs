using System.Runtime.CompilerServices;
using RecursiveAI.OneEcma;

namespace RecursiveAI.OneWasm.JavaScript;

/// <summary>Entry point of the WebAssembly JavaScript API (the <c>WebAssembly</c> object) for OneEcma.</summary>
/// <remarks>
/// <para>
/// Every realm of one engine shares one <see cref="WasmStore"/>, so memories, tables, globals and functions can
/// move between realms. Code is stopped by the engine's own means: <see cref="ScriptEngine.Terminate"/>,
/// <see cref="ScriptEngine.Interrupt"/>, cancellation and the wall clock end running WebAssembly with the same
/// exceptions as they end script, within a bounded amount of work.
/// </para>
/// <para>
/// <c>WebAssembly.compile</c> and the form of <c>instantiate</c> that takes bytes compile on the thread pool. Their
/// promises settle when the host runs the engine's completions (<see cref="ScriptEngine.RunHostCompletions"/>,
/// <see cref="ScriptEngine.RunUntilIdle"/> or an asynchronous evaluation); a host with an event loop of its own can
/// deliver them itself with <see cref="WasmJavaScriptOptions.TaskBridge"/>.
/// </para>
/// </remarks>
public static class WasmJavaScript
{
    private static readonly ConditionalWeakTable<ScriptEngine, EngineState> Engines = [];
    private static readonly ConditionalWeakTable<JsRealm, RealmBinding> Realms = [];

    /// <summary>
    /// Defines the <c>WebAssembly</c> namespace on a realm's global object. A second call for the same realm does
    /// nothing. Call it on the engine's thread. A run can be replayed only when the call is made from
    /// <see cref="ScriptEngineOptions.Configure"/> (and from <c>ReplayOptions.Configure</c> for the replay); called
    /// after the engine was made, it leaves the record log not replayable.
    /// </summary>
    /// <param name="realm">The realm.</param>
    /// <param name="options">
    /// Defaults when null. The limits and execution mode are those of the first call for the realm's engine; later
    /// calls cannot change them.
    /// </param>
    /// <exception cref="ArgumentNullException"><paramref name="realm"/> is null.</exception>
    public static void Install(JsRealm realm, WasmJavaScriptOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(realm);
        if (Realms.TryGetValue(realm, out _))
        {
            return;
        }

        options ??= new WasmJavaScriptOptions();
        if (!Engines.TryGetValue(realm.Engine, out EngineState? engine))
        {
            engine = new EngineState(realm.Engine, options.Limits, options.ExecutionMode);
            Engines.Add(realm.Engine, engine);
        }

        Realms.Add(realm, new RealmBinding(realm, engine, options));
    }
}

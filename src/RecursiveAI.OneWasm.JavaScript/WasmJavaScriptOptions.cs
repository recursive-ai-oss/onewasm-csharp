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
/// <remarks>
/// A host that drops the job which would call <paramref name="complete"/>, as when it stops a page's script, lets go
/// of the delegate too: the module bytes counted for the compile are given back once it has been collected.
/// </remarks>
public delegate JsValue WasmTaskBridge(JsRealm realm, Func<Task<object>> start, Func<object, JsValue> complete);

/// <summary>Settings of <see cref="WasmJavaScript.Install"/>.</summary>
public sealed record WasmJavaScriptOptions
{
    /// <summary>
    /// Bounds on modules and on what they use while running. Default <see cref="WasmLimits.Default"/>. What running
    /// them does and takes also counts against the engine's own <c>Fuel</c> and <c>MaxAllocatedBytes</c>.
    /// </summary>
    public WasmLimits Limits { get; init; } = WasmLimits.Default;

    /// <summary>
    /// How WebAssembly code is run, as <see cref="WasmStore.ExecutionMode"/>: every choice gives the same results
    /// and differs in speed. Default <see cref="WasmExecutionMode.Auto"/>. Like <see cref="Limits"/>, it is that
    /// of the first call for the realm's engine.
    /// </summary>
    public WasmExecutionMode ExecutionMode { get; init; } = WasmStore.DefaultExecutionMode;

    /// <summary>
    /// How compile promises are delivered. Default null: the engine's own host tasks, which the host pumps with
    /// <see cref="ScriptEngine.RunHostCompletions"/> or <see cref="ScriptEngine.RunUntilIdle"/>.
    /// </summary>
    public WasmTaskBridge? TaskBridge { get; init; }

    /// <summary>
    /// Asked on the engine's thread before script has a module's bytes compiled (<c>compile</c>, <c>instantiate</c>
    /// with bytes, the streaming forms and <c>new Module</c>; not <c>validate</c>, and not <c>instantiate</c> with a <c>Module</c>).
    /// Returning a message refuses: nothing is compiled and script gets a <c>CompileError</c> carrying it; null
    /// allows. A replayable host gives the same answers in a replay. Default null: everything is allowed.
    /// </summary>
    public Func<string?>? RefuseCompile { get; init; }

    /// <summary>
    /// Where <c>compileStreaming</c> and <c>instantiateStreaming</c> get a response's bytes, for a host that has a
    /// web platform. Default null: the two functions do not exist. The module is compiled while the bytes arrive,
    /// within <see cref="Limits"/>, and its promise is delivered by <see cref="TaskBridge"/>.
    /// <see cref="RefuseCompile"/> is asked after the source has accepted a response and before its body is read.
    /// A replayable host hands over the same bytes in a replay.
    /// </summary>
    public WasmStreamingSource? StreamingSource { get; init; }

    /// <summary>
    /// Cancelled by the host when the page or worker of this realm goes away, while its engine may run on for others.
    /// What the realm still compiles in the background (<c>compile</c>, <c>instantiate</c> with bytes and the
    /// streaming forms) then stops soon, queued or running, and lets go of its bytes. The promises of those calls,
    /// and of later ones, are never settled, because settling one would run script of a page that is gone; this
    /// holds however a <see cref="TaskBridge"/> ends its wait. It may be cancelled from any thread, and calls no
    /// script and no member of the host. A <see cref="IWasmStreamingBody"/> being read is not cancelled by it: the
    /// host lets go of its own source (a later <see cref="WasmStreamingSink.Write"/> cancels the body, as when a
    /// module is too large). Unlike <see cref="Limits"/> this is the realm's own, and the engine does not keep it.
    /// Synchronous compiles are not affected. Default: none.
    /// </summary>
    public CancellationToken CompileCancellation { get; init; }

    /// <summary>
    /// Put off building the namespace until script first reads <c>WebAssembly</c>, so that a realm which never does
    /// pays for little more than one property. Until then that property is a configurable accessor, which
    /// <c>Object.getOwnPropertyDescriptor</c> can tell from the data property it becomes. Default false.
    /// </summary>
    public bool DeferUntilUsed { get; init; }

    /// <summary>
    /// JavaScript Promise Integration: whether <c>WebAssembly.Suspending</c>, <c>WebAssembly.promising</c> and
    /// <c>WebAssembly.SuspendError</c> exist. Default false. Under a promising function most code of a large program
    /// is interpreted (see the guide), and scripts that find the feature use it, so such a program can be markedly
    /// slower with it than without.
    /// </summary>
    public bool PromiseIntegration { get; init; }
}

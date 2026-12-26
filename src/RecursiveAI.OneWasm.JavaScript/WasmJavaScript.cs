using System.Runtime.CompilerServices;
using RecursiveAI.OneEcma;

namespace RecursiveAI.OneWasm.JavaScript;

/// <summary>Entry point of the WebAssembly JavaScript API (the <c>WebAssembly</c> object) for OneEcma.</summary>
/// <remarks>
/// <para>
/// Every realm of one engine shares one <see cref="WasmStore"/>, so memories, tables, globals and functions can
/// move between realms. Its work counts against the script's <c>Fuel</c> and its memory against
/// <c>MaxAllocatedBytes</c>. Code is stopped by the engine's own means: <see cref="ScriptEngine.Terminate"/>,
/// <see cref="ScriptEngine.Interrupt"/>, cancellation and the wall clock end running WebAssembly with the same
/// exceptions as they end script, within a bounded amount of work, and so they do <c>new WebAssembly.Module</c>
/// and <c>validate</c> while script waits for them. Of these only <see cref="ScriptEngine.Terminate"/> ends
/// background compiles, whose promises are then never settled; after the others they settle when the engine runs
/// again. A streamed compile whose bytes have stopped coming does not notice <c>Terminate</c>: it ends at its next
/// <see cref="WasmStreamingSink.Write"/>, by <see cref="WasmJavaScriptOptions.CompileCancellation"/>, or when the
/// engine is collected.
/// </para>
/// <para>
/// <c>WebAssembly.compile</c> and the form of <c>instantiate</c> that takes bytes compile on the thread pool. Their
/// promises settle when the host runs the engine's completions (<see cref="ScriptEngine.RunHostCompletions"/>,
/// <see cref="ScriptEngine.RunUntilIdle"/> or an asynchronous evaluation); a host with an event loop of its own can
/// deliver them itself with <see cref="WasmJavaScriptOptions.TaskBridge"/>. <c>compileStreaming</c> and
/// <c>instantiateStreaming</c> exist when the host gives a <see cref="WasmJavaScriptOptions.StreamingSource"/>.
/// </para>
/// </remarks>
public static class WasmJavaScript
{
    private static readonly ConditionalWeakTable<ScriptEngine, EngineSettings> FirstSettings = [];
    private static readonly ConditionalWeakTable<ScriptEngine, EngineState> Engines = [];

    // For tests: the store of an engine that WebAssembly has been installed in.
    internal static WasmStore StoreOf(ScriptEngine engine) =>
        Engines.TryGetValue(engine, out EngineState? state) ? state.Store : throw new InvalidOperationException();
    private static readonly ConditionalWeakTable<JsRealm, Installation> Installed = [];
    private static readonly ConditionalWeakTable<JsRealm, RealmBinding> Bindings = [];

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
        if (Installed.TryGetValue(realm, out _))
        {
            return;
        }

        options ??= new WasmJavaScriptOptions();
        FirstSettings.TryAdd(realm.Engine, new EngineSettings(options.Limits, options.ExecutionMode));
        JsValue[] intrinsics = RealmBinding.Intrinsics(realm);
        if (options.DeferUntilUsed)
        {
            DefineAccessor(realm, options, intrinsics);
        }
        else
        {
            RealmBinding binding = Build(realm, options, intrinsics);
            realm.DefineData(realm.Global, "WebAssembly", JsValue.FromObject(binding.Namespace), JsAttributes.Method);
        }

        Installed.Add(realm, new Installation(options, intrinsics));
    }

    /// <summary>
    /// What to send of a <c>WebAssembly.Module</c> object so that another realm or engine has the module without
    /// compiling it again; null for any other value. Call it on the engine's thread.
    /// </summary>
    /// <param name="value">Any value of script's.</param>
    public static WasmModulePayload? GetModule(JsValue value) =>
        value.IsObject && value.AsObject is JsHostObject { Target: ModuleBox box }
            ? new WasmModulePayload(box.Module, box.Options)
            : null;

    /// <summary>
    /// Makes a <c>WebAssembly.Module</c> object in a realm of a module taken by <see cref="GetModule"/>. Its imports,
    /// exports, custom sections and instances are those of the original, compile options included. Call it on the
    /// engine's thread.
    /// <para>
    /// The module's size is charged to the engine's allocation limit each time, as for compiling those bytes, though
    /// they are shared and not copied. While the module is kept it also counts against
    /// <see cref="WasmLimits.MaxStoreBytes"/>, once however often it arrives.
    /// <see cref="WasmJavaScriptOptions.RefuseCompile"/> is not asked. A module is
    /// refused if this engine could not have compiled it; where the sender allowed more than this engine does, that
    /// is checked by validating the module again.
    /// </para>
    /// </summary>
    /// <param name="realm">A realm that <see cref="Install"/> was called for.</param>
    /// <param name="payload">The module.</param>
    /// <returns>A new object each time.</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="InvalidOperationException">WebAssembly was not installed in the realm.</exception>
    /// <exception cref="WasmCompileException">The module uses what this realm does not offer.</exception>
    /// <exception cref="WasmLimitException">The module exceeds a limit of this engine's <see cref="WasmLimits"/>.</exception>
    /// <exception cref="JsLimitException">The engine's allocation limit does not allow for it, or the engine was
    /// terminated.</exception>
    public static JsObject NewModule(JsRealm realm, WasmModulePayload payload)
    {
        ArgumentNullException.ThrowIfNull(realm);
        ArgumentNullException.ThrowIfNull(payload);
        if (!Installed.TryGetValue(realm, out Installation? installed))
        {
            throw new InvalidOperationException("WebAssembly was not installed in the realm.");
        }

        return Build(realm, installed.Options, installed.Intrinsics).NewModule(payload);
    }

    private sealed record Installation(WasmJavaScriptOptions Options, JsValue[] Intrinsics);

    // What an engine keeps of its first install. Not the options: a host's callbacks usually hold the document of
    // that realm, which must be free to go while the engine runs on for other realms.
    private sealed record EngineSettings(WasmLimits Limits, WasmExecutionMode ExecutionMode);

    // For tests.
    internal static EngineCompiles? CompilesOf(ScriptEngine engine) =>
        Engines.TryGetValue(engine, out EngineState? state) ? state.Compiles : null;

    // One binding for each realm, kept when its build is cut off so that the next attempt completes it.
    private static RealmBinding Build(JsRealm realm, WasmJavaScriptOptions options, JsValue[] intrinsics)
    {
        EngineState engine = Engines.GetValue(
            realm.Engine,
            static e =>
            {
                EngineSettings first = FirstSettings.TryGetValue(e, out EngineSettings? s)
                    ? s
                    : new EngineSettings(WasmLimits.Default, new WasmJavaScriptOptions().ExecutionMode);
                return new EngineState(e, first.Limits, first.ExecutionMode);
            });
        RealmBinding binding = Bindings.GetValue(realm, r => new RealmBinding(r, engine, options, intrinsics));
        binding.Build();
        return binding;
    }

    // The stand-in for the namespace: the first read or write makes it an ordinary data property.
    private static void DefineAccessor(JsRealm realm, WasmJavaScriptOptions options, JsValue[] intrinsics)
    {
        const string Name = "WebAssembly";
        JsValue describe = realm.Get(realm.Get(realm.Global, "Object").AsObject!, "getOwnPropertyDescriptor");
        JsObject? getter = null;

        // Script may hold the accessor's functions and call them after replacing or deleting the property, which
        // must then stay as script left it.
        void Replace(JsValue value)
        {
            JsValue property = realm.Call(
                describe, JsValue.Undefined, JsValue.FromObject(realm.Global), JsValue.FromString(Name));
            if (!property.IsObject)
            {
                return;
            }

            // A descriptor object inherits from Object.prototype, where script can put a "get" of its own.
            JsObject descriptor = property.AsObject!;
            realm.SetPrototypeOf(descriptor, null);

            // On a frozen global the accessor stays, and keeps answering with the namespace.
            if (realm.Get(descriptor, "get") is { IsObject: true } current && ReferenceEquals(current.AsObject, getter)
                && JsRealm.ToBoolean(realm.Get(descriptor, "configurable")))
            {
                realm.DefineData(realm.Global, Name, value, JsAttributes.Method);
            }
        }

        getter = realm.NewFunction(
            "get WebAssembly",
            0,
            (_, _) =>
            {
                JsValue ns = JsValue.FromObject(Build(realm, options, intrinsics).Namespace);
                Replace(ns);
                return ns;
            },
            runAgainInReplay: true);
        JsObject setter = realm.NewFunction(
            "set WebAssembly",
            1,
            (_, args) =>
            {
                Replace(args.Length > 0 ? args[0] : JsValue.Undefined);
                return JsValue.Undefined;
            },
            runAgainInReplay: true);
        realm.DefineAccessor(realm.Global, Name, getter, setter, JsAttributes.Configurable);
    }
}

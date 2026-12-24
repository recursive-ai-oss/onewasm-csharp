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
    private static readonly ConditionalWeakTable<ScriptEngine, WasmLimits> ConfiguredLimits = [];
    private static readonly ConditionalWeakTable<ScriptEngine, EngineState> Engines = [];
    private static readonly ConditionalWeakTable<JsRealm, object> Installed = [];

    /// <summary>
    /// Defines the <c>WebAssembly</c> namespace on a realm's global object. A second call for the same realm does
    /// nothing. Call it on the engine's thread. A run can be replayed only when the call is made from
    /// <see cref="ScriptEngineOptions.Configure"/> (and from <c>ReplayOptions.Configure</c> for the replay); called
    /// after the engine was made, it leaves the record log not replayable.
    /// </summary>
    /// <param name="realm">The realm.</param>
    /// <param name="options">
    /// Defaults when null. The limits are those of the first call for the realm's engine; later calls cannot change
    /// them.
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
        ConfiguredLimits.TryAdd(realm.Engine, options.Limits);
        JsValue[] intrinsics = RealmBinding.Intrinsics(realm);
        if (options.DeferUntilUsed)
        {
            DefineAccessor(realm, options, intrinsics);
        }
        else
        {
            Build(realm, options, intrinsics, exposeOnGlobal: true);
        }

        Installed.Add(realm, options);
    }

    private static RealmBinding Build(
        JsRealm realm, WasmJavaScriptOptions options, JsValue[] intrinsics, bool exposeOnGlobal)
    {
        EngineState engine = Engines.GetValue(
            realm.Engine, static e => new EngineState(e, ConfiguredLimits.TryGetValue(e, out WasmLimits? l) ? l : WasmLimits.Default));
        return new RealmBinding(realm, engine, options, intrinsics, exposeOnGlobal);
    }

    // The stand-in for the namespace: the first read or write makes it an ordinary data property.
    private static void DefineAccessor(JsRealm realm, WasmJavaScriptOptions options, JsValue[] intrinsics)
    {
        const string Name = "WebAssembly";
        JsValue describe = realm.Get(realm.Get(realm.Global, "Object").AsObject!, "getOwnPropertyDescriptor");
        RealmBinding? binding = null;
        JsObject? getter = null;

        // Script may hold the accessor's functions and call them after replacing or deleting the property, which
        // must then stay as script left it.
        void Replace(JsValue value)
        {
            JsValue property = realm.Call(
                describe, JsValue.Undefined, JsValue.FromObject(realm.Global), JsValue.FromString(Name));
            if (property.IsObject && realm.Get(property.AsObject!, "get") is { IsObject: true } current
                && ReferenceEquals(current.AsObject, getter))
            {
                realm.DefineData(realm.Global, Name, value, JsAttributes.Method);
            }
        }

        getter = realm.NewFunction(
            "get WebAssembly",
            0,
            (_, _) =>
            {
                binding ??= Build(realm, options, intrinsics, exposeOnGlobal: false);
                JsValue ns = JsValue.FromObject(binding.Namespace);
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

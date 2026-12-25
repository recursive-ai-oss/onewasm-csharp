using RecursiveAI.OneEcma;

namespace RecursiveAI.OneWasm.JavaScript;

/// <summary>The <c>WebAssembly</c> namespace of one realm (WebAssembly JavaScript Interface).</summary>
internal sealed partial class RealmBinding
{
    // What only script can do: error constructors, which are callable without new, and a few helpers for later.
    // It may run long after page script has changed the built-ins, so running it defines functions and returns
    // them, and nothing else: it names no global and reads no property. Everything it makes is put in place
    // through the host API, which the page's objects cannot intercept.
    private const string Script = """
        (function (construct, from, asIntN, iterator, PromiseConstructor, promiseResolve, then, apply,
                   ErrorConstructor, TypeErrorConstructor, freeze,
                   defineProperty, toStringTag, ProxyConstructor, preventExtensions) {
          'use strict';
          const resolve = v => apply(promiseResolve, PromiseConstructor, [v]);
          const errorType = () => {
            const C = function (message) {
              const options = arguments.length > 1 ? arguments[1] : void 0;
              return construct(ErrorConstructor, [message, options], new.target || C);
            };
            return C;
          };
          // An Exported GC Object: no properties and no prototype, and every change refused. A proxy over one
          // empty object that cannot be extended has exactly the internal methods the specification lists.
          const refuse = () => { throw new TypeErrorConstructor('a WebAssembly object cannot be changed'); };
          const no = () => false;
          const traps = freeze({
            __proto__: null, set: refuse, deleteProperty: refuse,
            defineProperty: no, preventExtensions: no, setPrototypeOf: no,
          });
          const empty = preventExtensions({ __proto__: null });
          return {
            opaque: () => new ProxyConstructor(empty, traps),
            CompileError: errorType(),
            LinkError: errorType(),
            RuntimeError: errorType(),
            SuspendError: errorType(),
            resolve,
            capability() {
              let accept, reject;
              const promise = new PromiseConstructor((a, b) => { accept = a; reject = b; });
              return { __proto__: null, promise, resolve: accept, reject };
            },
            freeze,
            // A descriptor without a prototype: nothing the page put on Object.prototype is part of it.
            classString(prototype, value) {
              defineProperty(prototype, toStringTag, { __proto__: null, value, configurable: true });
            },
            asIntN: v => asIntN(64, v),
            // ToBigInt: the most bits there can be, so that no value is cut short.
            exactBigInt: v => asIntN(9007199254740991, v),
            string: v => `${v}`,
            sequence(v) {
              const method = v === null || v === undefined ? undefined : v[iterator];
              if (typeof method !== 'function') throw new TypeErrorConstructor('the import did not return an iterable of results');
              return from({ [iterator]: () => apply(method, v, []) });
            },
            chain: (promise, next) => apply(then, promise, [next]),
            later: next => apply(then, resolve(), [next]),
            // await follows a promise without asking it for a then or a species, which a page can replace.
            async react(value, fulfilled, rejected) {
              let settled;
              try { settled = await value; } catch (e) { rejected(e); return; }
              fulfilled(settled);
            },
          };
        })
        """;

    // One brand for each interface in every realm, so that a member of one realm accepts an object of another
    // (Web IDL 3.7, "Interfaces").
    private static readonly JsBrand ModuleBrand = new("Module");
    private static readonly JsBrand InstanceBrand = new("Instance");
    private static readonly JsBrand MemoryBrand = new("Memory");
    private static readonly JsBrand TableBrand = new("Table");
    private static readonly JsBrand GlobalBrand = new("Global");

    private readonly JsRealm _realm;
    private readonly EngineState _engine;
    private readonly WasmTaskBridge _bridge;
    private readonly Func<string?>? _refuseCompile;
    private readonly WasmStreamingSource? _streamingSource;
    private readonly bool _promiseIntegration;
    private readonly CancellationToken _compileCancellation;

    private JsObject _compileError = null!;
    private JsObject _linkError = null!;
    private JsObject _runtimeError = null!;
    private JsValue _freeze;
    private JsValue _asIntN;
    private JsValue _exactBigInt;
    private JsValue _string;
    private JsValue _sequence;
    private JsValue _chain;
    private JsValue _later;
    private JsValue _react;
    private JsValue _opaque;

    private JsInterface _module = null!;
    private JsInterface _instance = null!;
    private JsInterface _memory = null!;
    private JsInterface _table = null!;
    private JsInterface _global = null!;

    // The paths of the intrinsics the script takes, in the order of its parameters.
    private static readonly string[][] IntrinsicPaths =
    [
        ["Reflect", "construct"], ["Array", "from"], ["BigInt", "asIntN"], ["Symbol", "iterator"], ["Promise"],
        ["Promise", "resolve"], ["Promise", "prototype", "then"], ["Reflect", "apply"], ["Error"], ["TypeError"],
        ["Object", "freeze"], ["Object", "defineProperty"], ["Symbol", "toStringTag"], ["Proxy"],
        ["Object", "preventExtensions"],
    ];

    /// <summary>The built-ins the namespace uses, read while the realm's globals are still its own.</summary>
    public static JsValue[] Intrinsics(JsRealm realm) => System.Array.ConvertAll(IntrinsicPaths, path =>
    {
        JsValue value = JsValue.FromObject(realm.Global);
        foreach (string name in path)
        {
            value = realm.Get(value.AsObject!, name);
        }

        return value;
    });

    private static JsValue Intrinsic(JsValue[] intrinsics, params string[] path) =>
        intrinsics[System.Array.FindIndex(IntrinsicPaths, p => p.AsSpan().SequenceEqual(path))];

    private readonly JsValue[] _intrinsics;
    private bool _built;
    private readonly PendingCompiles _pending = new();

    public RealmBinding(JsRealm realm, EngineState engine, WasmJavaScriptOptions options, JsValue[] intrinsics)
    {
        _realm = realm;
        _engine = engine;
        _intrinsics = intrinsics;
        _bridge = options.TaskBridge
            ?? ((r, start, complete) => JsMarshal.FromTask(r, "WebAssembly.compile", start, (_, result) => complete(result)));

        _refuseCompile = options.RefuseCompile;
        _streamingSource = options.StreamingSource;
        _promiseIntegration = options.PromiseIntegration;
        _compileCancellation = options.CompileCancellation;
    }

    public JsObject Namespace { get; private set; } = null!;

    /// <summary>
    /// Makes the namespace, once. A limit or a stop can end this part way: nothing is visible to script until the
    /// caller publishes <see cref="Namespace"/>, and calling again takes up the interfaces already made and
    /// defines every member afresh.
    /// </summary>
    public void Build()
    {
        if (_built)
        {
            return;
        }

        JsRealm realm = _realm;
        JsNamespace ns = realm.GetNamespace("WebAssembly") ?? realm.DefineNamespace("WebAssembly", exposeOnGlobal: false);
        Namespace = ns.ScriptObject;
        ns.Operation("validate", 1, (_, args) => Validate(args));
        ns.Operation("compile", 1, (_, args) => Compile(args), JsExtendedAttributes.ReturnsPromise);
        ns.Operation("instantiate", 1, (_, args) => Instantiate(args), JsExtendedAttributes.ReturnsPromise);
        if (_streamingSource is not null)
        {
            ns.Operation("compileStreaming", 1, (_, args) => CompileStreaming(args), JsExtendedAttributes.ReturnsPromise);
            ns.Operation("instantiateStreaming", 1, (_, args) => InstantiateStreaming(args), JsExtendedAttributes.ReturnsPromise);
        }


        _module = DefineModule();
        _instance = DefineInstance();
        _memory = DefineMemory();
        _table = DefineTable();
        _global = DefineGlobal();
        JsInterface[] exceptions = DefineExceptions(ns, _intrinsics);
        _suspending = _promiseIntegration ? DefineSuspending(ns) : null;

        JsValue setUp = realm.Evaluate(Script, "webassembly");
        JsObject helpers = realm.Call(setUp, JsValue.Undefined, _intrinsics).AsObject!;

        JsValue classString = realm.Get(helpers, "classString");
        foreach (JsInterface i in (JsInterface[])[_module, _instance, _memory, _table, _global, .. exceptions, .. _suspending is null ? [] : (JsInterface[])[_suspending]])
        {
            string name = realm.Get(i.Constructor, "name").AsString;
            realm.Call(classString, JsValue.Undefined, JsValue.FromObject(i.Prototype), JsValue.FromString("WebAssembly." + name));
            realm.DefineData(Namespace, name, JsValue.FromObject(i.Constructor), JsAttributes.Method);
        }

        _compileError = DefineError(helpers, "CompileError");
        _linkError = DefineError(helpers, "LinkError");
        _runtimeError = DefineError(helpers, "RuntimeError");
        if (_promiseIntegration)
        {
            _suspendError = DefineError(helpers, "SuspendError");
            _resolve = realm.Get(helpers, "resolve");
            _capability = realm.Get(helpers, "capability");
        }

        _freeze = realm.Get(helpers, "freeze");
        _asIntN = realm.Get(helpers, "asIntN");
        _exactBigInt = realm.Get(helpers, "exactBigInt");
        _string = realm.Get(helpers, "string");
        _sequence = realm.Get(helpers, "sequence");
        _chain = realm.Get(helpers, "chain");
        _later = realm.Get(helpers, "later");
        _react = realm.Get(helpers, "react");
        _opaque = realm.Get(helpers, "opaque");
        _built = true;
    }

    // A NativeError of the namespace (ECMA-262 "NativeError Object Structure"); returns its prototype.
    private JsObject DefineError(JsObject helpers, string name)
    {
        JsValue constructor = _realm.Get(helpers, name);
        JsObject function = constructor.AsObject!;
        JsObject error = Intrinsic(_intrinsics, "Error").AsObject!;
        _realm.SetPrototypeOf(function, error);
        JsObject prototype = _realm.NewObject(_realm.Get(error, "prototype").AsObject);
        _realm.DefineData(prototype, "constructor", constructor, JsAttributes.Method);
        _realm.DefineData(prototype, "name", JsValue.FromString(name), JsAttributes.Method);
        _realm.DefineData(prototype, "message", JsValue.FromString(""), JsAttributes.Method);
        _realm.DefineData(function, "name", JsValue.FromString(name), JsAttributes.Configurable);
        _realm.DefineData(function, "prototype", JsValue.FromObject(prototype), JsAttributes.None);
        _realm.DefineData(Namespace, name, constructor, JsAttributes.Method);
        return prototype;
    }

    private JsInterface Interface(JsBrand brand, int length, HostConstructor construct) =>
        _realm.GetInterface(brand) ?? _realm.DefineInterface(new JsInterfaceDefinition(brand.Name, brand)
        {
            ExposeOnGlobal = false,
            Constructor = construct,
            ConstructorLength = length,
        });

    // ---- errors ("Error Condition Mappings to JavaScript") ---------------------------------------------

    private JsException Error(JsObject prototype, string name, string message) =>
        new(JsValue.FromObject(_realm.NewErrorObject(prototype, name, message)));

    private JsException CompileError(string message) => Error(_compileError, "CompileError", message);

    private JsException LinkError(string message) => Error(_linkError, "LinkError", message);

    private JsException TypeError(string message) => _realm.NewException("TypeError", message);

    private JsException RangeError(string message) => _realm.NewException("RangeError", message);

    /// <summary>What script, or the host, sees for an error of the engine met while running or linking.</summary>
    private Exception Translate(WasmException error) => error switch
    {
        WasmTrapException => Error(_runtimeError, "RuntimeError", error.Message),
        WasmThrownException thrown => Escaped(thrown),
        WasmLinkException => LinkError(error.Message),
        WasmCompileException => CompileError(error.Message),
        WasmLimitException { Kind: WasmLimitKind.CallDepth } => RangeError("Maximum call stack size exceeded"),
        // Script cannot catch these, as it cannot catch the engine's own limits.
        WasmLimitException { Kind: WasmLimitKind.Work or WasmLimitKind.Time or WasmLimitKind.Terminated } =>
            new OperationCanceledException(error.Message, error),
        _ => RangeError(error.Message),
    };

    // ---- arguments -------------------------------------------------------------------------------------

    private static JsValue Argument(ReadOnlySpan<JsValue> args, int index) =>
        index < args.Length ? args[index] : JsValue.Undefined;

    private void Require(ReadOnlySpan<JsValue> args, int count, string member)
    {
        if (args.Length < count)
        {
            throw TypeError($"{member}: {count} argument{(count == 1 ? "" : "s")} required, but {args.Length} found.");
        }
    }

    private string ToStringValue(JsValue value) =>
        value.IsString ? value.AsString : _realm.Call(_string, JsValue.Undefined, value).AsString;

    private static T? Platform<T>(JsValue value)
        where T : class =>
        value.IsObject && value.AsObject is JsHostObject { Target: T target } ? target : null;

    private T RequirePlatform<T>(JsValue value, string member, string type)
        where T : class =>
        Platform<T>(value) ?? throw TypeError($"{member}: the argument is not a WebAssembly.{type} object.");

    // Web IDL converts the arguments in order, so this comes before an options argument is read.
    private void RequireBufferSource(JsValue value, string member)
    {
        if (!value.IsObject || !JsRealm.IsBufferSource(value.AsObject!))
        {
            throw TypeError($"{member}: the argument must be an ArrayBuffer or a view on one.");
        }
    }

    /// <summary>"Get a copy of the bytes held by the buffer source" (Web IDL); a shared buffer is not allowed.</summary>
    private byte[] CopyBytes(JsValue value, string member, bool compiles = true)
    {
        RequireBufferSource(value, member);
        JsObject source = value.AsObject!;
        JsObject buffer = JsRealm.IsTypedArray(source) || JsRealm.IsDataView(source)
            ? JsRealm.GetViewInfo(source).Buffer
            : source;
        if (JsRealm.IsSharedArrayBuffer(buffer))
        {
            throw TypeError($"{member}: the bytes must not be shared.");
        }

        // Before the bytes are copied or looked at: a host's refusal costs nothing.
        if (compiles && _refuseCompile?.Invoke() is { } refusal)
        {
            throw CompileError($"{member}: {refusal}");
        }

        if (JsRealm.IsDetached(source) || (source != buffer && JsRealm.GetViewInfo(source).IsOutOfBounds))
        {
            return [];
        }

        ReadOnlySpan<byte> bytes = _realm.GetBytes(source);
        if (bytes.Length > _engine.Limits.MaxModuleSize)
        {
            throw CompileError($"{member}: the module is larger than {_engine.Limits.MaxModuleSize} bytes.");
        }

        byte[] copy = bytes.ToArray();

        // Charges the copy to the engine's allocation limit, so that script cannot queue copies without bound.
        _realm.NewArrayBuffer(copy);
        return copy;
    }
}

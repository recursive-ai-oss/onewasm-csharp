using RecursiveAI.OneEcma;

namespace RecursiveAI.OneWasm.JavaScript;

/// <summary>The <c>WebAssembly</c> namespace of one realm (WebAssembly JavaScript Interface).</summary>
internal sealed partial class RealmBinding
{
    // What is simpler or only possible in script: the three error constructors (callable without new) and the class
    // strings. It names no global, since page script may have replaced any of them by the time it runs: what it
    // needs of them is passed in, as Intrinsics captured it.
    private const string Script = """
        (function (ns, interfaces, construct, define, create, setPrototypeOf, freeze, from, asIntN, iterator,
                   toStringTag, PromiseConstructor, promiseResolve, then, apply, ErrorConstructor, TypeErrorConstructor) {
          'use strict';
          const resolve = v => apply(promiseResolve, PromiseConstructor, [v]);
          for (const i of interfaces) {
            define(i.prototype, toStringTag, { value: 'WebAssembly.' + i.name, configurable: true });
            define(ns, i.name, { value: i, writable: true, configurable: true });
          }
          const errors = [];
          for (const name of ['CompileError', 'LinkError', 'RuntimeError']) {
            const C = function (message, ...rest) {
              return construct(ErrorConstructor, [message, rest[0]], new.target || C);
            };
            setPrototypeOf(C, ErrorConstructor);
            const prototype = create(ErrorConstructor.prototype, {
              constructor: { value: C, writable: true, configurable: true },
              name: { value: name, writable: true, configurable: true },
              message: { value: '', writable: true, configurable: true },
            });
            define(C, 'name', { value: name, configurable: true });
            define(C, 'prototype', { value: prototype, writable: false });
            define(ns, name, { value: C, writable: true, configurable: true });
            errors.push(prototype);
          }
          return {
            compileError: errors[0],
            linkError: errors[1],
            runtimeError: errors[2],
            freeze,
            asIntN: v => asIntN(64, v),
            string: v => `${v}`,
            sequence(v) {
              const method = v === null || v === undefined ? undefined : v[iterator];
              if (typeof method !== 'function') throw new TypeErrorConstructor('the import did not return an iterable of results');
              return from({ [iterator]: () => apply(method, v, []) });
            },
            chain: (promise, next) => apply(then, promise, [next]),
            later: next => apply(then, resolve(), [next]),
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

    private readonly JsObject _compileError;
    private readonly JsObject _linkError;
    private readonly JsObject _runtimeError;
    private readonly JsValue _freeze;
    private readonly JsValue _asIntN;
    private readonly JsValue _string;
    private readonly JsValue _sequence;
    private readonly JsValue _chain;
    private readonly JsValue _later;

    private readonly JsInterface _module;
    private readonly JsInterface _instance;
    private readonly JsInterface _memory;
    private readonly JsInterface _table;
    private readonly JsInterface _global;

    // The paths of the intrinsics the script takes after its first two parameters, in their order.
    private static readonly string[][] IntrinsicPaths =
    [
        ["Reflect", "construct"], ["Object", "defineProperty"], ["Object", "create"], ["Object", "setPrototypeOf"],
        ["Object", "freeze"], ["Array", "from"], ["BigInt", "asIntN"], ["Symbol", "iterator"], ["Symbol", "toStringTag"],
        ["Promise"], ["Promise", "resolve"], ["Promise", "prototype", "then"], ["Reflect", "apply"], ["Error"], ["TypeError"],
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

    public RealmBinding(
        JsRealm realm, EngineState engine, WasmJavaScriptOptions options, JsValue[] intrinsics, bool exposeOnGlobal)
    {
        _realm = realm;
        _engine = engine;
        _bridge = options.TaskBridge
            ?? ((r, start, complete) => JsMarshal.FromTask(r, "WebAssembly.compile", start, (_, result) => complete(result)));

        _refuseCompile = options.RefuseCompile;

        JsNamespace ns = realm.DefineNamespace("WebAssembly", exposeOnGlobal);
        Namespace = ns.ScriptObject;
        ns.Operation("validate", 1, (_, args) => Validate(args));
        ns.Operation("compile", 1, (_, args) => Compile(args), JsExtendedAttributes.ReturnsPromise);
        ns.Operation("instantiate", 1, (_, args) => Instantiate(args), JsExtendedAttributes.ReturnsPromise);

        _module = DefineModule();
        _instance = DefineInstance();
        _memory = DefineMemory();
        _table = DefineTable();
        _global = DefineGlobal();
        JsInterface[] exceptions = DefineExceptions(ns, intrinsics);

        JsValue setUp = realm.Evaluate(Script, "webassembly");
        JsValue interfaces = JsValue.FromObject(realm.NewArray(
            new[] { _module, _instance, _memory, _table, _global }.Concat(exceptions).Select(i => JsValue.FromObject(i.Constructor))));
        JsObject helpers = realm.Call(
            setUp, JsValue.Undefined, [JsValue.FromObject(Namespace), interfaces, .. intrinsics]).AsObject!;

        _compileError = realm.Get(helpers, "compileError").AsObject!;
        _linkError = realm.Get(helpers, "linkError").AsObject!;
        _runtimeError = realm.Get(helpers, "runtimeError").AsObject!;
        _freeze = realm.Get(helpers, "freeze");
        _asIntN = realm.Get(helpers, "asIntN");
        _string = realm.Get(helpers, "string");
        _sequence = realm.Get(helpers, "sequence");
        _chain = realm.Get(helpers, "chain");
        _later = realm.Get(helpers, "later");
    }

    public JsObject Namespace { get; }

    private JsInterface Interface(JsBrand brand, int length, HostConstructor construct) =>
        _realm.DefineInterface(new JsInterfaceDefinition(brand.Name, brand)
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

    /// <summary>"Get a copy of the bytes held by the buffer source" (Web IDL); a shared buffer is not allowed.</summary>
    private byte[] CopyBytes(JsValue value, string member, bool compiles = true)
    {
        if (!value.IsObject || !JsRealm.IsBufferSource(value.AsObject!))
        {
            throw TypeError($"{member}: the argument must be an ArrayBuffer or a view on one.");
        }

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

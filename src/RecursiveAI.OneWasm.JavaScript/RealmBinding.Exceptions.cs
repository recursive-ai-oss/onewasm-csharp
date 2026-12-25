using System.Runtime.CompilerServices;
using RecursiveAI.OneEcma;

namespace RecursiveAI.OneWasm.JavaScript;

// Tag, Exception, JSTag and exceptions crossing between script and WebAssembly (WebAssembly JavaScript Interface,
// sections "Tags" and "Exceptions").
internal sealed partial class RealmBinding
{
    // What Web IDL's sequence conversion and a stack trace need of script. Like the namespace's script it names no
    // global: it may run after page script has replaced them.
    private const string ExceptionScript = """
        (function (from, apply, iterator, ErrorConstructor, TypeErrorConstructor) {
          'use strict';
          return {
            list(v) {
              const method = v === null || (typeof v !== 'object' && typeof v !== 'function') ? undefined : v[iterator];
              if (typeof method !== 'function') throw new TypeErrorConstructor('a sequence is required');
              return from({ [iterator]: () => apply(method, v, []) });
            },
            trace: () => new ErrorConstructor().stack,
          };
        })
        """;

    private static readonly JsBrand TagBrand = new("Tag");
    private static readonly JsBrand ExceptionBrand = new("Exception");

    private JsInterface _tag = null!;
    private JsInterface _exception = null!;
    private JsValue _list;
    private JsValue _trace;
    private JsObject? _jsTagObject;

    private JsInterface[] DefineExceptions(JsNamespace ns, JsValue[] intrinsics)
    {
        JsObject helpers = _realm.Call(
            _realm.Evaluate(ExceptionScript, "webassembly"),
            JsValue.Undefined,
            [
                Intrinsic(intrinsics, "Array", "from"), Intrinsic(intrinsics, "Reflect", "apply"),
                Intrinsic(intrinsics, "Symbol", "iterator"), Intrinsic(intrinsics, "Error"), Intrinsic(intrinsics, "TypeError"),
            ]).AsObject!;
        _list = _realm.Get(helpers, "list");
        _trace = _realm.Get(helpers, "trace");
        _tag = DefineTag();
        _exception = DefineException();
        ns.Attribute("JSTag", (_, _) => JsValue.FromObject(TagObject(_engine.JsTag)));
        return [_tag, _exception];
    }

    private JsInterface DefineTag()
    {
        const string member = "WebAssembly.Tag";
        JsInterface tag = Interface(TagBrand, 1, (args, newTarget) =>
        {
            JsObject descriptor = Descriptor(args, member);
            JsValue parameters = _realm.Get(descriptor, "parameters");
            WasmValueType[] types = [.. Sequence(parameters).Select(ParameterType)];
            if (types.Length > _engine.Limits.MaxParameters)
            {
                throw TypeError($"{member}: more than {_engine.Limits.MaxParameters} parameters.");
            }

            WasmTag created = Create(() => _engine.Store.CreateTag(new WasmTagType(types)));
            JsHostObject wrapper = _tag.NewObject(new TagBox(created), newTarget);
            _engine.Tags.Add(created, wrapper);
            return JsValue.FromObject(wrapper);
        });

        // From the type reflection proposal, which the tag tests use.
        tag.Operation("type", 0, (self, _) =>
        {
            JsObject type = _realm.NewObject();
            _realm.DefineData(type, "parameters", Array(((TagBox)self.Target).Tag.TagType.Parameters
                .Select(p => JsValue.FromString(p == WasmValueType.FuncRef ? "anyfunc" : p.ToString()))));
            return JsValue.FromObject(type);
        });
        return tag;
    }

    private WasmValueType ParameterType(JsValue name) => ToStringValue(name) switch
    {
        "i32" => WasmValueType.I32,
        "i64" => WasmValueType.I64,
        "f32" => WasmValueType.F32,
        "f64" => WasmValueType.F64,
        "v128" => WasmValueType.V128,
        "externref" => WasmValueType.ExternRef,
        "anyfunc" => WasmValueType.FuncRef,
        _ => throw TypeError("WebAssembly.Tag: not a value type."),
    };

    private JsInterface DefineException()
    {
        JsInterface exception = Interface(ExceptionBrand, 2, (args, newTarget) =>
        {
            const string member = "WebAssembly.Exception";
            Require(args, 2, member);
            WasmTag tag = RequirePlatform<TagBox>(args[0], member, "Tag").Tag;
            JsValue[] payload = Sequence(args[1]);
            JsValue options = Argument(args, 2);
            if (!options.IsUndefined && !options.IsNull && !options.IsObject)
            {
                throw TypeError($"{member}: the options must be an object.");
            }

            bool traced = options.IsObject && JsRealm.ToBoolean(_realm.Get(options.AsObject!, "traceStack"));
            if (tag == _engine.JsTag)
            {
                throw TypeError($"{member}: exceptions of WebAssembly.JSTag are the values script throws.");
            }

            IReadOnlyList<WasmValueType> types = tag.TagType.Parameters;
            if (payload.Length != types.Count)
            {
                throw TypeError($"{member}: the tag takes {types.Count} values, not {payload.Length}.");
            }

            var values = new WasmValue[payload.Length];
            for (int i = 0; i < values.Length; i++)
            {
                RequireScriptType(types[i], member);
                values[i] = Convert(payload[i], types[i]);
            }

            WasmThrownException thrown = Create(() => new WasmThrownException(tag, values));
            var box = new ExceptionBox(thrown, traced ? _realm.Call(_trace, JsValue.Undefined) : JsValue.Undefined);
            JsHostObject wrapper = _exception.NewObject(box, newTarget);
            _engine.Exceptions.Add(thrown, wrapper);
            return JsValue.FromObject(wrapper);
        });

        exception.Operation("getArg", 2, (self, args) =>
        {
            const string member = "WebAssembly.Exception.getArg";
            Require(args, 2, member);
            WasmTag tag = RequirePlatform<TagBox>(args[0], member, "Tag").Tag;

            // Web IDL's [EnforceRange] would make a bad index a TypeError; the web platform tests want RangeError.
            double index = Math.Truncate(_realm.ToNumber(args[1]));
            WasmThrownException thrown = ((ExceptionBox)self.Target).Exception;
            if (thrown.Tag != tag)
            {
                throw TypeError($"{member}: the exception has another tag.");
            }

            if (!(index >= 0 && index < thrown.Values.Count))
            {
                throw RangeError($"{member}: the index is out of range.");
            }

            WasmValue value = thrown.Values[(int)index];
            RequireScriptType(value.Type, member);
            return ToJs(value);
        });
        exception.Operation("is", 1, (self, args) =>
        {
            const string member = "WebAssembly.Exception.is";
            Require(args, 1, member);
            WasmTag tag = RequirePlatform<TagBox>(args[0], member, "Tag").Tag;
            return JsValue.FromBoolean(((ExceptionBox)self.Target).Exception.Tag == tag);
        });
        exception.Attribute("stack", self => ((ExceptionBox)self.Target).Stack);
        return exception;
    }

    private JsValue[] Sequence(JsValue value)
    {
        JsObject list = _realm.Call(_list, JsValue.Undefined, value).AsObject!;
        int length = (int)_realm.ToNumber(_realm.Get(list, "length"));
        var items = new JsValue[length];
        for (int i = 0; i < length; i++)
        {
            items[i] = _realm.Get(list, i.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        return items;
    }

    private void RequireScriptType(WasmValueType type, string member)
    {
        if (type == WasmValueType.V128 || (type.IsReference && type.Top == ExnHierarchy))
        {
            throw TypeError($"{member}: a value of type {type} cannot cross between JavaScript and WebAssembly.");
        }
    }

    private JsObject TagObject(WasmTag tag) =>
        _engine.IsJsTag(tag) ? JsTagObject(tag)
        : _engine.Tags.TryGetValue(tag, out JsObject? existing) ? existing
        : Remember(_engine.Tags, tag, _tag.NewObject(new TagBox(tag)));

    // The JavaScript tag lives as long as the engine, and its object belongs to the realm that asked first. So the
    // engine holds the object weakly and each realm that has seen it holds it: script always finds the same one,
    // and a released realm is not kept by an object nobody else has.
    private JsObject JsTagObject(WasmTag tag)
    {
        if (_jsTagObject is null)
        {
            if (_engine.JsTagObject is not { } held || !held.TryGetTarget(out JsObject? shared))
            {
                shared = _tag.NewObject(new TagBox(tag));
                _engine.JsTagObject = new WeakReference<JsObject>(shared);
            }

            _jsTagObject = shared;
        }

        return _jsTagObject;
    }

    // "Create a host function": whatever the function throws is thrown in the WebAssembly that called it. An
    // Exception object is its own exception; any other value is one of JSTag. Stops and limits are not
    // JsExceptions, so they pass every handler.
    private WasmHostCallback Throwing(WasmHostCallback callback) => (caller, arguments, results) =>
    {
        try
        {
            callback(caller, arguments, results);
        }
        catch (JsException error)
        {
            throw Thrown(error);
        }
    };

    // The exception WebAssembly sees when script throws.
    private WasmThrownException Thrown(JsException error)
    {
        JsValue value = error.Value;
        if (Platform<ExceptionBox>(value) is { } box)
        {
            return box.Exception;
        }

        var thrown = new WasmThrownException(_engine.JsTag, ToWasm(value, WasmValueType.ExternRef));
        _engine.ScriptExceptions.Add(thrown, error);
        return thrown;
    }

    // What script sees of an exception no WebAssembly handler caught ("call an Exported Function").
    private JsException Escaped(WasmThrownException thrown)
    {
        if (thrown.Tag == _engine.JsTag)
        {
            // The exception script threw, if it was script, so that its stack and report survive the trip.
            return _engine.ScriptExceptions.TryGetValue(thrown, out JsException? original)
                ? original
                : new JsException(ToJs(thrown.Values[0]));
        }

        if (!_engine.Exceptions.TryGetValue(thrown, out JsObject? wrapper))
        {
            wrapper = Remember(
                _engine.Exceptions, thrown, _exception.NewObject(new ExceptionBox(thrown, JsValue.Undefined)));
        }

        return new JsException(JsValue.FromObject(wrapper));
    }
}

internal sealed partial class EngineState
{
    /// <summary>The JavaScript exception tag, one for all realms of the engine, made at its first use.</summary>
    public WasmTag JsTag => _jsTag ??= Store.CreateTag(new WasmTagType(WasmValueType.ExternRef));

    private WasmTag? _jsTag;

    /// <summary>Whether this is <see cref="JsTag"/>, without making it.</summary>
    public bool IsJsTag(WasmTag tag) => tag == _jsTag;

    public WeakReference<JsObject>? JsTagObject { get; set; }

    public ConditionalWeakTable<WasmTag, JsObject> Tags { get; } = [];

    public ConditionalWeakTable<WasmThrownException, JsObject> Exceptions { get; } = [];

    /// <summary>What script threw, for each exception of <see cref="JsTag"/> made from it.</summary>
    public ConditionalWeakTable<WasmThrownException, JsException> ScriptExceptions { get; } = [];
}

internal sealed record TagBox(WasmTag Tag);

internal sealed record ExceptionBox(WasmThrownException Exception, JsValue Stack);

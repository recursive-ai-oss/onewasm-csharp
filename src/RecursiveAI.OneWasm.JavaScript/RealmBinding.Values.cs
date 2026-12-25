using RecursiveAI.OneEcma;
using RecursiveAI.OneWasm.Runtime;

namespace RecursiveAI.OneWasm.JavaScript;

// ToJSValue, ToWebAssemblyValue, exported functions and host functions.
internal sealed partial class RealmBinding
{
    // The deterministic profile: a NaN that enters or leaves is the positive canonical one.
    private static readonly float CanonicalSingle = BitConverter.UInt32BitsToSingle(0x7FC00000);
    private static readonly double CanonicalDouble = BitConverter.UInt64BitsToDouble(0x7FF8000000000000);

    // The tops of the reference hierarchies, as the binary format codes them.
    private const byte FuncHierarchy = 0x70;
    private const byte ExnHierarchy = 0x69;

    private JsValue ToJs(WasmValue value)
    {
        WasmValueType type = value.Type;
        if (type == WasmValueType.I32)
        {
            return JsValue.FromNumber(value.AsInt32());
        }

        if (type == WasmValueType.I64)
        {
            return JsValue.FromBigInt(value.AsInt64());
        }

        if (type == WasmValueType.F32)
        {
            float single = value.AsSingle();
            return JsValue.FromNumber(float.IsNaN(single) ? CanonicalDouble : single);
        }

        if (type == WasmValueType.F64)
        {
            double number = value.AsDouble();
            return JsValue.FromNumber(double.IsNaN(number) ? CanonicalDouble : number);
        }

        if (type.Top == ExnHierarchy || value.AsReference() is WasmThrownException)
        {
            throw TypeError("An exnref cannot cross into JavaScript.");
        }

        // "ToJSValue": what a reference refers to decides, whatever its static type. The only host values in this
        // store are boxed script values.
        return value.AsReference() switch
        {
            null => JsValue.Null,
            WasmFunction function => JsValue.FromObject(ExportedFunction(function)),
            I31 small => JsValue.FromNumber(small.Value),
            WasmObject made => JsValue.FromObject(ExportedObject(made)),
            JsValue script => script,
            _ => throw TypeError($"A value of type {type} cannot cross between JavaScript and WebAssembly."),
        };
    }

    // "A new Exported GC Object": one for each structure or array, so that identity survives the border.
    private JsObject ExportedObject(WasmObject made)
    {
        if (_engine.Objects.TryGetValue(made, out JsObject? existing))
        {
            return existing;
        }

        JsObject created = _realm.Call(_opaque, JsValue.Undefined).AsObject!;
        _engine.Objects.Add(made, created);
        _engine.ExportedObjects.Add(created, made);
        return created;
    }

    private WasmValue ToWasm(JsValue value, WasmValueType type)
    {
        if (type == WasmValueType.I32)
        {
            return WasmValue.FromInt32(ToInt32(_realm.ToNumber(value)));
        }

        if (type == WasmValueType.I64)
        {
            JsValue big = _realm.Call(_asIntN, JsValue.Undefined, value);
            return WasmValue.FromInt64((long)big.AsBigInt);
        }

        if (type == WasmValueType.F32)
        {
            double number = _realm.ToNumber(value);
            return WasmValue.FromSingle(double.IsNaN(number) ? CanonicalSingle : (float)number);
        }

        if (type == WasmValueType.F64)
        {
            double number = _realm.ToNumber(value);
            return WasmValue.FromDouble(double.IsNaN(number) ? CanonicalDouble : number);
        }

        return TryToReference(value, type, out WasmValue reference)
            ? reference
            : throw TypeError($"The value is not of the type {type}.");
    }

    // "ToWebAssemblyValue" for a reference type; false where the specification throws a TypeError.
    private bool TryToReference(JsValue value, WasmValueType type, out WasmValue result)
    {
        result = default;
        byte hierarchy = type.IsReference ? type.Top : (byte)0;
        if (hierarchy is 0 or ExnHierarchy)
        {
            return false;
        }

        object? reference = null;
        if (value.IsNull)
        {
        }
        else if (hierarchy == FuncHierarchy)
        {
            if (!value.IsObject || !_engine.ExportedFunctions.TryGetValue(value.AsObject!, out WasmFunction? function))
            {
                return false;
            }

            reference = function;
        }
        else
        {
            reference = HostReference(value);
        }

        if (!Casts.Is(reference, type))
        {
            return false;
        }

        result = WasmValue.FromReference(type, reference);
        return true;
    }

    // A script value as a reference of the any or extern hierarchy: a small integer is an i31, an exported
    // object is the structure or array it stands for, and anything else stays a host value.
    private object HostReference(JsValue value)
    {
        if (value.IsNumber)
        {
            double number = value.AsNumber;
            if (number >= -0x4000_0000 && number < 0x4000_0000 && number == Math.Truncate(number))
            {
                // Charged like one made by ref.i31. A refusal is a WasmLimitException, for the caller to translate.
                return _engine.Store.NewI31((int)number);
            }
        }
        else if (value.IsObject && _engine.ExportedObjects.TryGetValue(value.AsObject!, out WasmObject? made))
        {
            return made;
        }

        return value;
    }

    private static int ToInt32(double number) =>
        double.IsFinite(number) ? unchecked((int)(long)(Math.Truncate(number) % 4294967296.0)) : 0;

    // "A new Exported Function": one object per function, whichever realm asks first.
    private JsObject ExportedFunction(WasmFunction function)
    {
        if (_engine.Functions.TryGetValue(function, out JsObject? existing))
        {
            return existing;
        }

        string name = _engine.HostFunctionNames.TryGetValue(function, out string? index)
            ? index
            : function.Index.ToString(System.Globalization.CultureInfo.InvariantCulture);
        JsObject created = _realm.NewFunction(
            name, function.FunctionType.Parameters.Length, (_, args) => Call(function, args), runAgainInReplay: true);
        _engine.Functions.Add(function, created);
        _engine.ExportedFunctions.Add(created, function);
        return created;
    }

    private JsValue Call(WasmFunction function, ReadOnlySpan<JsValue> args)
    {
        WasmFunctionType type = function.FunctionType;
        RequireScriptTypes(type);
        var arguments = new WasmValue[type.Parameters.Length];
        var results = new WasmValue[type.Results.Length];
        try
        {
            for (int i = 0; i < arguments.Length; i++)
            {
                arguments[i] = ToWasm(Argument(args, i), type.Parameters[i]);
            }

            function.Call(arguments, results);
        }
        catch (WasmException error)
        {
            // Anything else, a script exception thrown by an import above all, passes through as it is.
            throw Translate(error);
        }

        return Result(results);
    }

    // What a call of a function gives script.
    private JsValue Result(WasmValue[] results) => results.Length switch
    {
        0 => JsValue.Undefined,
        1 => ToJs(results[0]),
        _ => Array(results.Select(ToJs)),
    };

    private void RequireScriptTypes(WasmFunctionType type)
    {
        foreach (WasmValueType each in type.Parameters)
        {
            RequireScriptType(each);
        }

        foreach (WasmValueType each in type.Results)
        {
            RequireScriptType(each);
        }
    }

    private void RequireScriptType(WasmValueType type)
    {
        if (type.IsReference && type.Top == ExnHierarchy)
        {
            throw TypeError("A function with an exnref parameter or result cannot be called across JavaScript.");
        }

        if (type == WasmValueType.V128)
        {
            throw TypeError("A function with a v128 parameter or result cannot be called across JavaScript.");
        }
    }

    // A function given to an import: itself if it is exported by WebAssembly, else "create a host function".
    private WasmFunction? ImportFunction(JsValue value, WasmFunctionType type, int index)
    {
        // Without the option a Suspending object of another realm is not a function, like any other object.
        if (_promiseIntegration && Platform<SuspendingBox>(value) is { } suspending)
        {
            return SuspendingFunction(suspending.Function, type, index);
        }

        if (!JsRealm.IsCallable(value))
        {
            return null;
        }

        if (_engine.ExportedFunctions.TryGetValue(value.AsObject!, out WasmFunction? exported))
        {
            return exported;
        }

        WasmFunction host = _engine.Store.CreateFunction(type, Throwing((_, arguments, results) =>
            ReturnValues(type, CallImport(value, type, arguments), results)));
        _engine.HostFunctionNames.Add(host, index.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return host;
    }

    private JsValue CallImport(JsValue function, WasmFunctionType type, ReadOnlySpan<WasmValue> arguments)
    {
        RequireScriptTypes(type);
        var args = new JsValue[arguments.Length];
        for (int i = 0; i < args.Length; i++)
        {
            args[i] = ToJs(arguments[i]);
        }

        return _realm.Call(function, JsValue.Undefined, args);
    }

    // What an import returned, as the results of its type.
    private void ReturnValues(WasmFunctionType type, JsValue returned, Span<WasmValue> results)
    {
        if (results.Length == 1)
        {
            results[0] = ToWasm(returned, type.Results[0]);
        }
        else if (results.Length > 1)
        {
            JsObject values = _realm.Call(_sequence, JsValue.Undefined, returned).AsObject!;
            if (_realm.ToNumber(_realm.Get(values, "length")) != results.Length)
            {
                throw TypeError($"The import must return {results.Length} results.");
            }

            for (int i = 0; i < results.Length; i++)
            {
                results[i] = ToWasm(_realm.Get(values, i.ToString(System.Globalization.CultureInfo.InvariantCulture)), type.Results[i]);
            }
        }
    }

    private WasmGlobal? ImportGlobal(JsValue value, WasmGlobalType type)
    {
        if (Platform<GlobalBox>(value) is { } box)
        {
            return box.Global;
        }

        WasmValueType of = type.ValueType;
        WasmValue initial;
        if (of.IsReference)
        {
            if (!TryToReference(value, of, out initial))
            {
                return null;
            }
        }
        else if (of == WasmValueType.I64 ? value.IsBigInt : of != WasmValueType.V128 && value.IsNumber)
        {
            initial = ToWasm(value, of);
        }
        else
        {
            return null;
        }

        return _engine.Store.CreateGlobal(new WasmGlobalType(of, Mutable: false), initial);
    }
}

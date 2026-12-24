using RecursiveAI.OneEcma;

namespace RecursiveAI.OneWasm.JavaScript;

// ToJSValue, ToWebAssemblyValue, exported functions and host functions.
internal sealed partial class RealmBinding
{
    // The deterministic profile: a NaN that enters or leaves is the positive canonical one.
    private static readonly float CanonicalSingle = BitConverter.UInt32BitsToSingle(0x7FC00000);
    private static readonly double CanonicalDouble = BitConverter.UInt64BitsToDouble(0x7FF8000000000000);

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

        if (type == WasmValueType.ExnRef || value.AsReference() is WasmThrownException)
        {
            throw TypeError("An exnref cannot cross into JavaScript.");
        }

        // A function crosses whatever its static type. The only host values in this store are boxed script values;
        // structures, arrays and i31 values have no script form here.
        return value.AsReference() switch
        {
            null => JsValue.Null,
            WasmFunction function => JsValue.FromObject(ExportedFunction(function)),
            JsValue script => script,
            _ => throw TypeError($"A value of type {type} cannot cross between JavaScript and WebAssembly."),
        };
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

        if (type == WasmValueType.FuncRef)
        {
            if (value.IsNull)
            {
                return WasmValue.FromFunction(null);
            }

            return value.IsObject && _engine.ExportedFunctions.TryGetValue(value.AsObject!, out WasmFunction? function)
                ? WasmValue.FromFunction(function)
                : throw TypeError("The value is not null or a function exported by WebAssembly.");
        }

        if (type == WasmValueType.ExternRef)
        {
            return WasmValue.FromExternal(value.IsNull ? null : (object)value);
        }

        throw TypeError($"A value of type {type} cannot cross between JavaScript and WebAssembly.");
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
        for (int i = 0; i < arguments.Length; i++)
        {
            arguments[i] = ToWasm(Argument(args, i), type.Parameters[i]);
        }

        var results = new WasmValue[type.Results.Length];
        try
        {
            function.Call(arguments, results);
        }
        catch (WasmException error)
        {
            // Anything else, a script exception thrown by an import above all, passes through as it is.
            throw Translate(error);
        }

        return results.Length switch
        {
            0 => JsValue.Undefined,
            1 => ToJs(results[0]),
            _ => Array(results.Select(ToJs)),
        };
    }

    private void RequireScriptTypes(WasmFunctionType type)
    {
        if (type.Parameters.Contains(WasmValueType.ExnRef) || type.Results.Contains(WasmValueType.ExnRef))
        {
            throw TypeError("A function with an exnref parameter or result cannot be called across JavaScript.");
        }

        if (type.Parameters.Contains(WasmValueType.V128) || type.Results.Contains(WasmValueType.V128))
        {
            throw TypeError("A function with a v128 parameter or result cannot be called across JavaScript.");
        }
    }

    // A function given to an import: itself if it is exported by WebAssembly, else "create a host function".
    private WasmFunction? ImportFunction(JsValue value, WasmFunctionType type, int index)
    {
        if (!JsRealm.IsCallable(value))
        {
            return null;
        }

        if (_engine.ExportedFunctions.TryGetValue(value.AsObject!, out WasmFunction? exported))
        {
            return exported;
        }

        WasmFunction host = _engine.Store.CreateFunction(type, Throwing((_, arguments, results) =>
        {
            RequireScriptTypes(type);
            var args = new JsValue[arguments.Length];
            for (int i = 0; i < args.Length; i++)
            {
                args[i] = ToJs(arguments[i]);
            }

            JsValue returned = _realm.Call(value, JsValue.Undefined, args);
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
        }));
        _engine.HostFunctionNames.Add(host, index.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return host;
    }

    private WasmGlobal? ImportGlobal(JsValue value, WasmGlobalType type)
    {
        if (Platform<GlobalBox>(value) is { } box)
        {
            return box.Global;
        }

        WasmValueType of = type.ValueType;
        bool fits = of == WasmValueType.I64 ? value.IsBigInt
            : of == WasmValueType.I32 || of == WasmValueType.F32 || of == WasmValueType.F64 ? value.IsNumber
            : of != WasmValueType.V128;
        if (!fits || (of == WasmValueType.FuncRef && !value.IsNull
            && !(value.IsObject && _engine.ExportedFunctions.TryGetValue(value.AsObject!, out _))))
        {
            return null;
        }

        return _engine.Store.CreateGlobal(new WasmGlobalType(of, Mutable: false), ToWasm(value, of));
    }
}

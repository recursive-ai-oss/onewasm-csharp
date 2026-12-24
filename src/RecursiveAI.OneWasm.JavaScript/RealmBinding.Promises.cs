using RecursiveAI.OneEcma;
using RecursiveAI.OneWasm.Runtime;

namespace RecursiveAI.OneWasm.JavaScript;

// WebAssembly.Suspending and WebAssembly.promising (WebAssembly JavaScript Interface, "JavaScript Promise
// Integration"). A promising function runs its export as a call that can pause; a Suspending import pauses it
// until a promise settles. Everything that runs on the way is script of the engine's own jobs or functions that
// run again in a replay, so a recorded run plays back.
internal sealed partial class RealmBinding
{
    private static readonly JsBrand SuspendingBrand = new("Suspending");

    private JsInterface _suspending = null!;
    private JsObject _suspendError = null!;
    private JsValue _resolve;
    private JsValue _capability;

    private JsInterface DefineSuspending(JsNamespace ns)
    {
        JsInterface suspending = Interface(SuspendingBrand, 1, (args, newTarget) =>
        {
            const string member = "WebAssembly.Suspending";
            Require(args, 1, member);
            if (!JsRealm.IsCallable(args[0]))
            {
                throw TypeError($"{member}: the argument is not a function.");
            }

            return JsValue.FromObject(_suspending.NewObject(new SuspendingBox(args[0]), newTarget));
        });
        ns.Operation("promising", 1, (_, args) => Promising(args));
        return suspending;
    }

    // "promising(wasmFunc)": a new function each time.
    private JsValue Promising(ReadOnlySpan<JsValue> args)
    {
        Require(args, 1, "WebAssembly.promising");
        if (!args[0].IsObject || !_engine.ExportedFunctions.TryGetValue(args[0].AsObject!, out WasmFunction? function))
        {
            throw TypeError("WebAssembly.promising: the argument is not a function exported by WebAssembly.");
        }

        return JsValue.FromObject(_realm.NewFunction(
            "", function.FunctionType.Parameters.Length, (_, a) => RunPromising(function, a), runAgainInReplay: true));
    }

    // "Run a Promising function": it starts at once, and whatever ends it settles the promise.
    private JsValue RunPromising(WasmFunction function, ReadOnlySpan<JsValue> args)
    {
        JsObject capability = _realm.Call(_capability, JsValue.Undefined).AsObject!;
        var call = new PromisingCall(function, _realm.Get(capability, "resolve"), _realm.Get(capability, "reject"));
        JsValue[] given = args.ToArray();
        Advance(call, results =>
        {
            WasmFunctionType type = function.FunctionType;
            RequireScriptTypes(type);
            var arguments = new WasmValue[type.Parameters.Length];
            for (int i = 0; i < arguments.Length; i++)
            {
                arguments[i] = ToWasm(Argument(given, i), type.Parameters[i]);
            }

            return _engine.Store.Invoke(function, arguments, results, suspendable: true);
        });
        return _realm.Get(capability, "promise");
    }

    // Runs the call up to its end or its next pause.
    private void Advance(PromisingCall call, Func<WasmValue[], WasmStore.PausedCall?> step)
    {
        try
        {
            var results = new WasmValue[call.Function.FunctionType.Results.Length];
            if (step(results) is { } paused)
            {
                Await(call, paused);
            }
            else
            {
                _realm.Call(call.Resolve, JsValue.Undefined, Result(results));
            }
        }
        catch (JsException error)
        {
            _realm.Call(call.Reject, JsValue.Undefined, error.Value);
        }
        catch (WasmException error)
        {
            // What script cannot catch ends the run here too.
            Exception seen = Translate(error);
            if (seen is not JsException thrown)
            {
                throw seen;
            }

            _realm.Call(call.Reject, JsValue.Undefined, thrown.Value);
        }
    }

    // The paused call is held by these two reactions alone: if the promise never settles, both go with it.
    private void Await(PromisingCall call, WasmStore.PausedCall paused)
    {
        JsValue fulfilled = JsValue.FromObject(_realm.NewFunction(
            "",
            1,
            (_, a) =>
            {
                JsValue value = Argument(a, 0);
                Advance(call, results =>
                {
                    // "Coerce a JavaScript return": what it throws is thrown where the call paused.
                    WasmFunctionType type = paused.Import.FunctionType;
                    var values = new WasmValue[type.Results.Length];
                    WasmThrownException? thrown = null;
                    try
                    {
                        ReturnValues(type, value, values);
                    }
                    catch (JsException error)
                    {
                        thrown = Thrown(error);
                    }

                    return _engine.Store.Resume(paused, values, thrown, results);
                });
                return JsValue.Undefined;
            },
            runAgainInReplay: true));
        JsValue rejected = JsValue.FromObject(_realm.NewFunction(
            "",
            1,
            (_, a) =>
            {
                var error = new JsException(Argument(a, 0));
                Advance(call, results => _engine.Store.Resume(paused, [], Thrown(error), results));
                return JsValue.Undefined;
            },
            runAgainInReplay: true));
        _realm.Call(_react, JsValue.Undefined, (JsValue)paused.Awaited, fulfilled, rejected);
    }

    // "Create a suspending function": its result is always waited for, a promise or not.
    private WasmFunction SuspendingFunction(JsValue function, WasmFunctionType type, int index)
    {
        WasmFunction host = _engine.Store.CreateFunction(type, Throwing((_, arguments, _) =>
        {
            if (!_engine.Store.CanSuspend)
            {
                throw Error(
                    _suspendError,
                    "SuspendError",
                    "A suspending function was called without a promising function, or with JavaScript between.");
            }

            JsValue returned = CallImport(function, type, arguments);
            _engine.Store.Suspend(_realm.Call(_resolve, JsValue.Undefined, returned));
        }));
        host.Suspends = true;
        _engine.HostFunctionNames.Add(host, index.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return host;
    }

    private sealed record PromisingCall(WasmFunction Function, JsValue Resolve, JsValue Reject);
}

internal sealed record SuspendingBox(JsValue Function);

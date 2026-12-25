using RecursiveAI.OneEcma;

namespace RecursiveAI.OneWasm.JavaScript;

// compileStreaming and instantiateStreaming (WebAssembly Web API).
internal sealed partial class RealmBinding
{
    private JsValue CompileStreaming(ReadOnlySpan<JsValue> args)
    {
        const string member = "WebAssembly.compileStreaming";
        Require(args, 1, member);
        JsValue source = ToPromise(args[0]);
        CompileOptions options = ReadCompileOptions(Argument(args, 1), member);
        return CompileResponse(source, options, member);
    }

    private JsValue InstantiateStreaming(ReadOnlySpan<JsValue> args)
    {
        const string member = "WebAssembly.instantiateStreaming";
        Require(args, 1, member);
        JsValue source = ToPromise(args[0]);
        JsValue importObject = ImportObject(Argument(args, 1), member);
        CompileOptions options = ReadCompileOptions(Argument(args, 2), member);
        return InstantiateCompiled(CompileResponse(source, options, member), importObject, member);
    }

    // Web IDL converts the arguments in order, and the source, a Promise<Response>, comes first: a thenable is
    // asked for its "then" before any compile option is read.
    private JsValue ToPromise(JsValue source)
    {
        if (_realm.AsPromise(source) is not null)
        {
            return source;
        }

        JsPromise promise = _realm.NewPromise();
        promise.Resolve(source);
        return promise.Value;
    }

    // "Compile a potential WebAssembly response".
    private JsValue CompileResponse(JsValue source, CompileOptions options, string member)
    {
        JsPromise result = _realm.NewPromise();
        React(
            source,
            response =>
            {
                // Not even the source is asked: what it or cancelling a body does can run the page's script.
                if (_compileCancellation.IsCancellationRequested)
                {
                    return;
                }

                try
                {
                    ReadResponse(response, options, member, result);
                }
                catch (JsException error)
                {
                    RejectCompile(result, error.Value);
                }
            },
            error => RejectCompile(result, error));
        return result.Value;
    }

    // Reactions that nothing the page did to Promise.prototype.then has a say in. They are host functions, run
    // again in a replay, so that what they call is repeated too.
    private void React(JsValue value, Action<JsValue> fulfilled, Action<JsValue> rejected)
    {
        JsValue Function(Action<JsValue> react) => JsValue.FromObject(_realm.NewFunction(
            "",
            1,
            (_, a) =>
            {
                react(Argument(a, 0));
                return JsValue.Undefined;
            },
            runAgainInReplay: true));
        _realm.Call(_react, JsValue.Undefined, value, Function(fulfilled), Function(rejected));
    }

    private void ReadResponse(JsValue response, CompileOptions options, string member, JsPromise result)
    {
        IWasmStreamingBody body = _streamingSource!(_realm, response);

        // Before the first byte is read.
        if (_refuseCompile?.Invoke() is { } refusal)
        {
            body.Cancel();
            throw CompileError($"{member}: {refusal}");
        }

        var pending = new PendingCompile(_pending, _engine.Compiles, _realm);
        // As for compile: cancelled by whatever stops the engine's run.
        CancellationToken stop = _realm.Engine.StopToken;
        pending.Charge.Stop = stop;
        ReleaseOnCancel(pending);
        var compiler = new WasmStreamingCompiler(
            _engine.Limits, ScriptFeatures, abandoned: Abandoned(
                new WeakReference<ScriptEngine>(_realm.Engine),
                new WeakReference<TaskCompletionSource<object>>(pending.Outcome), pending.Charge, stop),
            cancellationToken: _compileCancellation, owner: _engine.Compiles.Owner, admit: pending.Charge.TryAdd);
        var sink = new WasmStreamingSink(_realm, body, compiler, pending, stop);
        try
        {
            // The module resolves the caller's promise from here and the bridge's gets nothing, so that script sees
            // one resolution with it, as from compile: resolving reads the module's "then".
            Func<object, JsValue> complete = outcome =>
            {
                pending.Release();
                if (_compileCancellation.IsCancellationRequested || stop.IsCancellationRequested || _realm.IsReleased)
                {
                    return JsValue.Undefined;
                }

                switch (outcome)
                {
                    case WasmModule module:
                        result.Resolve(JsValue.FromObject(NewModule(module, options)));
                        return JsValue.Undefined;
                    case WasmException error:
                        throw CompileError($"{member}: {error.Message}");
                    default:
                        throw new JsException(((WasmStreamingSink.Failure)outcome).Reason);
                }
            };
            pending.Charge.Watch(complete);
            JsValue compiled = _bridge(_realm, Outcome(sink), complete);
            React(compiled, static _ => { }, error =>
            {
                pending.Release();
                RejectCompile(result, error);
            });

            body.Read(sink);
        }
        catch (JsException error)
        {
            sink.Fail(error.Value);
            pending.Release();
            throw;
        }
        catch
        {
            // The host's own exception goes where one from any host function goes; the compile does not outlive it.
            sink.Abandon();
            pending.Release();
            throw;
        }
    }

    // Apart from the lambda above, whose captures hold the realm.
    private static Func<Task<object>> Outcome(WasmStreamingSink sink) => () => sink.Outcome;
}

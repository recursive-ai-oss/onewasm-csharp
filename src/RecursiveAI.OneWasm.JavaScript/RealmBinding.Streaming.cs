using RecursiveAI.OneEcma;

namespace RecursiveAI.OneWasm.JavaScript;

// compileStreaming and instantiateStreaming (WebAssembly Web API).
internal sealed partial class RealmBinding
{
    private JsValue CompileStreaming(ReadOnlySpan<JsValue> args)
    {
        const string member = "WebAssembly.compileStreaming";
        Require(args, 1, member);
        CompileOptions options = ReadCompileOptions(Argument(args, 1), member);
        return CompileResponse(args[0], options, member);
    }

    private JsValue InstantiateStreaming(ReadOnlySpan<JsValue> args)
    {
        const string member = "WebAssembly.instantiateStreaming";
        Require(args, 1, member);
        JsValue importObject = ImportObject(Argument(args, 1), member);
        CompileOptions options = ReadCompileOptions(Argument(args, 2), member);
        return InstantiateCompiled(CompileResponse(args[0], options, member), importObject, member);
    }

    // "Compile a potential WebAssembly response".
    private JsValue CompileResponse(JsValue source, CompileOptions options, string member)
    {
        JsPromise result = _realm.NewPromise();
        React(
            source,
            response =>
            {
                try
                {
                    ReadResponse(response, options, member, result);
                }
                catch (JsException error)
                {
                    result.Reject(error.Value);
                }
            },
            result.Reject);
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

        var sink = new WasmStreamingSink(_realm, body, new WasmStreamingCompiler(_engine.Limits, ScriptFeatures));
        try
        {
            JsValue compiled = _bridge(_realm, Outcome(sink), outcome => outcome switch
            {
                WasmModule module => JsValue.FromObject(NewModule(module, options)),
                WasmException error => throw CompileError($"{member}: {error.Message}"),
                _ => throw new JsException(((WasmStreamingSink.Failure)outcome).Reason),
            });
            React(compiled, result.Resolve, result.Reject);

            body.Read(sink);
        }
        catch (JsException error)
        {
            sink.Fail(error.Value);
            throw;
        }
        catch
        {
            // The host's own exception goes where one from any host function goes; the compile does not outlive it.
            sink.Abandon();
            throw;
        }
    }

    // Apart from the lambda above, whose captures hold the realm.
    private static Func<Task<object>> Outcome(WasmStreamingSink sink) => () => sink.Outcome;
}

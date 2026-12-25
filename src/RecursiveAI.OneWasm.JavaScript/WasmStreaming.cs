using RecursiveAI.OneEcma;

namespace RecursiveAI.OneWasm.JavaScript;

/// <summary>
/// Gives <c>compileStreaming</c> and <c>instantiateStreaming</c> their bytes. It is called on the engine's thread
/// with what script passed, once any promise has been followed, and makes the checks the WebAssembly Web API
/// leaves to the platform: that the value is a <c>Response</c> with the type <c>application/wasm</c> and no
/// parameters, that it is CORS-same-origin with an ok status, and that its body is neither disturbed nor locked.
/// It reads nothing yet. Throwing <see cref="JsException"/>, a <c>TypeError</c> for a failed check, rejects the
/// promise with that value.
/// </summary>
/// <param name="realm">The realm whose function was called.</param>
/// <param name="response">The value.</param>
/// <returns>The body to read.</returns>
public delegate IWasmStreamingBody WasmStreamingSource(JsRealm realm, JsValue response);

/// <summary>
/// The body of a response that a <see cref="WasmStreamingSource"/> accepted. Exactly one of the two members is
/// called first, on the engine's thread.
/// </summary>
public interface IWasmStreamingBody
{
    /// <summary>
    /// Starts reading: hands every piece to <see cref="WasmStreamingSink.Write"/> as it arrives, then calls
    /// <see cref="WasmStreamingSink.Complete"/> or <see cref="WasmStreamingSink.Fail"/>. It may do all of that
    /// before it returns, or later from the host's event loop. Until one of the two is called the host should keep
    /// its event loop alive, as for any request in flight.
    /// </summary>
    /// <param name="sink">Where the bytes go.</param>
    void Read(WasmStreamingSink sink);

    /// <summary>
    /// No more bytes are wanted: cancel the body. Called instead of <see cref="Read"/> when compiling is refused,
    /// and after it, possibly from inside <see cref="WasmStreamingSink.Write"/>, when the compile has ended early
    /// because the module is too large or the engine was terminated.
    /// </summary>
    void Cancel();
}

/// <summary>
/// Where a <see cref="IWasmStreamingBody"/> puts a module's bytes. Call it on the engine's thread. Once the module is
/// complete, has failed or is no longer wanted, further calls do nothing. A host that gives a page up can call
/// <see cref="Fail"/> to let go of the bytes at once. A host whose runs are replayed calls it from a host member or a
/// function made with <c>runAgainInReplay</c>, as for any other call into the engine.
/// </summary>
public sealed class WasmStreamingSink
{
    private readonly JsRealm _realm;
    private readonly IWasmStreamingBody _body;
    private readonly WasmStreamingCompiler _compiler;

    // The WasmModule, the WasmException that says why there is none, or the source's Failure.
    private readonly TaskCompletionSource<object> _outcome;
    private readonly PendingCompile _pending;
    private bool _ended;

    internal WasmStreamingSink(
        JsRealm realm, IWasmStreamingBody body, WasmStreamingCompiler compiler, PendingCompile pending)
    {
        _pending = pending;
        _outcome = pending.Outcome;
        _realm = realm;
        _body = body;
        _compiler = compiler;

        var outcome = new WeakReference<TaskCompletionSource<object>>(_outcome);
        Forward(compiler.Completion, outcome);
        //XX EndOnTerminate(compiler, outcome, realm.Engine);
    }

    // A stream whose bytes stop coming has no work that would notice that the engine was terminated. Its stop token
    // says so, and says the same of a stop that ends only the current run, which leaves the stream alone. A token
    // that has fired for such a stop says nothing later: the stream then ends with its next bytes, or with its
    // engine.
    private static void EndOnTerminate(
        WasmStreamingCompiler compiler, WeakReference<TaskCompletionSource<object>> outcome, ScriptEngine engine) =>
        // The token is read on the pool, away from the call from script: a token read there makes OneEcma drop what
        // the call promised once any stop fires it.
        ThreadPool.UnsafeQueueUserWorkItem(
            static state => Watch(state.compiler, state.outcome, state.engine),
            (compiler: new WeakReference<WasmStreamingCompiler>(compiler), outcome,
                engine: new WeakReference<ScriptEngine>(engine)),
            preferLocal: false);

    // The token holds all three weakly, as a stream that never ends must still go with its realm, and the outcome is
    // what the engine waits for, so it is there for as long as anything does.
    private static void Watch(
        WeakReference<WasmStreamingCompiler> compiler, WeakReference<TaskCompletionSource<object>> outcome,
        WeakReference<ScriptEngine> engine)
    {
        if (!compiler.TryGetTarget(out WasmStreamingCompiler? compiling) || compiling.Completion.IsCompleted
            || !engine.TryGetTarget(out ScriptEngine? running))
        {
            return;
        }

        CancellationTokenRegistration registration = running.StopToken.UnsafeRegister(
            static state =>
            {
                (var working, var waiting, var owner) = ((
                    WeakReference<WasmStreamingCompiler>, WeakReference<TaskCompletionSource<object>>,
                    WeakReference<ScriptEngine>))state!;
                if (!owner.TryGetTarget(out ScriptEngine? stopped) || !stopped.IsTerminated)
                {
                    return;
                }

                if (waiting.TryGetTarget(out TaskCompletionSource<object>? target))
                {
                    target.TrySetResult(new Failure(JsValue.Undefined));
                }

                if (working.TryGetTarget(out WasmStreamingCompiler? stalled))
                {
                    stalled.Cancel();
                }
            },
            (compiler, outcome, engine));
        compiling.Completion.ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted(() => registration.Unregister());
    }

    // Static, and holding the outcome weakly: the compile is run from a root, which must not hold the realm. The
    // compiler's task ends by itself on a module too large, and otherwise after Complete.
    private static void Forward(Task<WasmModule> compiled, WeakReference<TaskCompletionSource<object>> weak) =>
        compiled.ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted(() =>
        {
            if (!weak.TryGetTarget(out TaskCompletionSource<object>? target))
            {
                return;
            }

            if (compiled.IsCompletedSuccessfully)
            {
                target.TrySetResult(compiled.Result);
            }
            else if (compiled.IsCanceled)
            {
                target.TrySetResult(new Failure(JsValue.Undefined));
            }
            else if (compiled.Exception!.InnerException is WasmException error)
            {
                target.TrySetResult(error);
            }
            else
            {
                target.TrySetException(compiled.Exception.InnerException!);
            }
        });

    internal sealed record Failure(JsValue Reason);

    internal Task<object> Outcome => _outcome.Task;

    /// <summary>
    /// Takes the next piece of the body. It is copied before this returns, so script may change the buffer it came
    /// from, and charged to the engine's allocation limit.
    /// </summary>
    /// <param name="bytes">The next bytes, any number of them.</param>
    public void Write(ReadOnlySpan<byte> bytes)
    {
        if (_ended || bytes.IsEmpty)
        {
            return;
        }

        // A terminated engine takes no more.
        if (_realm.Engine.IsTerminated)
        {
            Abandon();
            _body.Cancel();
            return;
        }

        bool wanted = false;
        try
        {
            byte[] copy = bytes.ToArray();
            _realm.NewArrayBuffer(copy);
            wanted = _compiler.Append(copy);
        }
        catch (JsException error)
        {
            // Kept before the compile is abandoned below, which would otherwise give its own outcome.
            _outcome.TrySetResult(new Failure(error.Value));
            throw;
        }
        catch (Exception error)
        {
            _outcome.TrySetException(error);
            throw;
        }
        finally
        {
            // False for a module too large; thrown out of, when the engine refuses the allocation or stops.
            if (!wanted)
            {
                // The compiler says why at once; its continuation may not have run yet.
                if (_compiler.Completion.Exception?.InnerException is WasmException error)
                {
                    _outcome.TrySetResult(error);
                }

                Abandon();
                _body.Cancel();
            }
        }
    }

    /// <summary>Says that the body has ended. The module is then compiled, or refused.</summary>
    public void Complete()
    {
        if (!_ended)
        {
            _ended = true;
            _pending.Expect();
            _compiler.FinishAsync();
        }
    }

    /// <summary>Says that the body could not be read: the promise is rejected with <paramref name="reason"/>.</summary>
    /// <param name="reason">What script gets, as the read gave it.</param>
    public void Fail(JsValue reason)
    {
        if (!_ended)
        {
            _outcome.TrySetResult(new Failure(reason));
            Abandon();
        }
    }

    // Ends the compile, keeping an outcome it already has.
    internal void Abandon()
    {
        _ended = true;
        _compiler.Cancel();
        _outcome.TrySetResult(new Failure(JsValue.Undefined));
    }
}

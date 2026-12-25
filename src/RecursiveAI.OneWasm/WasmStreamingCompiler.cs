using RecursiveAI.OneWasm.Binary;
using RecursiveAI.OneWasm.Validation;

namespace RecursiveAI.OneWasm;

/// <summary>
/// Compiles one module while its bytes arrive: <see cref="Append"/> each piece as it comes, then
/// <see cref="FinishAsync"/>. Function bodies are validated as they become whole, on the thread pool and on no more
/// threads than <see cref="WasmModule.Compile"/> uses, so a large module is ready soon after its last byte. The
/// module and the errors are those of <see cref="WasmModule.Compile"/> on all the bytes; errors are reported at the
/// end, except a module larger than <see cref="WasmLimits.MaxModuleSize"/>. No thread waits for bytes.
/// </summary>
/// <remarks>
/// One caller at a time may give it bytes; <see cref="Cancel"/> may be called from any thread. Until the result is
/// decided, a token that can be cancelled keeps the compiler and its bytes alive: when giving a module up under a
/// long-lived token, call <see cref="Cancel"/> rather than dropping the compiler.
/// </remarks>
public sealed class WasmStreamingCompiler
{
    private readonly Lock _gate = new();
    private readonly WasmLimits _limits;
    private readonly WasmFeatures _features;
    private readonly CancellationToken _cancellationToken;
    private readonly CancellationTokenRegistration _registration;
    private readonly TaskCompletionSource<WasmModule> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // What the work on the pool looks at, so that it stops soon after nothing wants the module.
    private readonly Func<bool>? _abandoned;
    private readonly Action _poll;
    private volatile bool _cancelled;

    // The bytes so far. A longer array takes this one's place as they arrive; no size the module declares
    // is ever allocated.
    private byte[] _bytes = [];
    private int _length;
    private bool _finished;

    // Set once nothing more is wanted: the result is decided, or is being made.
    private bool _closed;

    // Something is wrong with the module; compiling it whole, at the end, says what.
    private bool _failed;

    // Workers take turns at reading sections, one at a time, and validate the bodies that reading finds.
    private StreamingParser? _parser;
    private bool _parsing;
    private int _parsed;
    private int _needed = 8;
    private bool _parsedAll;
    private Queue<(int Function, int Length)> _ready = new();
    private Stack<CodeWalker> _walkers = new();
    private long _readyBytes;
    private int _workers;
    private int _threads = 1;

    /// <summary>Starts a module.</summary>
    /// <param name="limits">Bounds on the module; <see cref="WasmLimits.Default"/> when null.</param>
    /// <param name="cancellationToken">Cancels the compile, as <see cref="Cancel"/> does.</param>
    public WasmStreamingCompiler(WasmLimits? limits = null, CancellationToken cancellationToken = default)
        : this(limits, WasmFeatures.All, cancellationToken: cancellationToken)
    {
    }

    internal WasmStreamingCompiler(
        WasmLimits? limits, WasmFeatures features, Func<bool>? abandoned = null,
        CancellationToken cancellationToken = default)
    {
        _abandoned = abandoned;
        _poll = Poll;
        _limits = limits ?? WasmLimits.Default;
        _features = features;
        _cancellationToken = cancellationToken;
        _parser = new StreamingParser(_limits, features, _poll, cancellationToken);
        _registration = cancellationToken.UnsafeRegister(static self => ((WasmStreamingCompiler)self!).Cancel(), this);
    }

    /// <summary>Whether the whole bytes had to be compiled in one piece at the end: only a bad module should.</summary>
    internal bool CompiledWhole { get; private set; }

    /// <summary>What <see cref="FinishAsync"/> returns; it can fail before that, on a module too large.</summary>
    internal Task<WasmModule> Completion => _result.Task;

    /// <summary>Takes the next piece of the module. It is copied, so the buffer may be reused at once.</summary>
    /// <param name="bytes">The next bytes, any number of them.</param>
    /// <returns>
    /// False when no more are wanted, because the compile has been cancelled or has already failed;
    /// <see cref="FinishAsync"/> then gives the reason.
    /// </returns>
    /// <exception cref="InvalidOperationException"><see cref="FinishAsync"/> has been called.</exception>
    public bool Append(ReadOnlySpan<byte> bytes)
    {
        WasmLimitException error;
        lock (_gate)
        {
            if (_finished)
            {
                throw new InvalidOperationException("The module has been finished.");
            }

            if (_closed)
            {
                return false;
            }

            if (bytes.Length <= _limits.MaxModuleSize - _length)
            {
                try
                {
                    Store(bytes);
                    if (!_failed && !_parsing && _length >= _needed)
                    {
                        Start();
                    }

                    return true;
                }
                catch (OutOfMemoryException)
                {
                    error = WasmModule.OutOfMemory();
                }
            }
            else
            {
                error = new WasmLimitException(WasmLimitKind.ModuleSize, $"The module is larger than {_limits.MaxModuleSize} bytes.");
            }

            Release();
        }

        _registration.Dispose();
        _result.TrySetException(error);
        return false;
    }

    /// <summary>Says that the module is complete. Further calls return the same task.</summary>
    /// <returns>The module.</returns>
    /// <exception cref="WasmCompileException">The module is malformed or invalid.</exception>
    /// <exception cref="WasmLimitException">The module exceeds a limit.</exception>
    /// <exception cref="OperationCanceledException">The compile was cancelled.</exception>
    public Task<WasmModule> FinishAsync()
    {
        lock (_gate)
        {
            if (!_finished)
            {
                _finished = true;
                if (!_closed && _workers == 0)
                {
                    Start();
                }
            }
        }

        return _result.Task;
    }

    /// <summary>
    /// Gives the compile up and lets go of the bytes: threads still checking them stop soon after. Does not change a
    /// result already decided.
    /// </summary>
    public void Cancel()
    {
        _cancelled = true;
        lock (_gate)
        {
            Release();
        }

        _registration.Unregister();
        _result.TrySetCanceled(_cancellationToken.IsCancellationRequested ? _cancellationToken : new CancellationToken(true));
    }

    private void Release()
    {
        _closed = true;
        _bytes = [];
        _length = 0;
        _parser = null;
        _ready = new();
        _walkers = new();
    }

    private void Store(ReadOnlySpan<byte> bytes)
    {
        int needed = _length + bytes.Length;
        if (needed > _bytes.Length)
        {
            long size = Math.Min(Math.Max(2L * _bytes.Length, 4096), _limits.MaxModuleSize);
            byte[] longer = new byte[Math.Max(size, needed)];
            _bytes.AsSpan(0, _length).CopyTo(longer);
            _bytes = longer;
        }

        bytes.CopyTo(_bytes.AsSpan(_length));
        _length = needed;
    }

    // Thrown through the walk of a body, and through the second pass over the whole module.
    private void Poll()
    {
        if (_cancelled || _abandoned?.Invoke() == true)
        {
            throw new OperationCanceledException();
        }
    }

    // Under the lock.
    private void Start()
    {
        if (_workers < _threads)
        {
            _workers++;
            ThreadPool.UnsafeQueueUserWorkItem(static self => self.Work(), this, preferLocal: false);
        }
    }

    private void Work()
    {
        var batch = new List<int>();
        while (true)
        {
            StreamingParser parser;
            CodeWalker? walker = null;
            byte[] bytes;
            int length;
            bool all;
            bool parse = false;
            lock (_gate)
            {
                (bytes, length, all) = (_bytes, _length, _finished);
                if (!_closed && !_failed && !_parsing && ((length != _parsed && length >= _needed) || (all && !_parsedAll)))
                {
                    parse = _parsing = true;
                }
                else if (!_closed && !_failed && _ready.Count > 0)
                {
                    batch.Clear();
                    for (int size = 0; size < ModuleValidator.ChunkBytes && _ready.TryDequeue(out (int Function, int Length) next); size += next.Length)
                    {
                        _readyBytes -= next.Length;
                        batch.Add(next.Function);
                    }

                    _walkers.TryPop(out walker);
                }
                else
                {
                    // The last one to leave a finished module makes the result.
                    if (--_workers > 0 || !_finished || _closed)
                    {
                        return;
                    }

                    _closed = true;
                    break;
                }

                parser = _parser!;
            }

            try
            {
                if (parse)
                {
                    parser.Advance(bytes, length, Found, _cancellationToken);
                }
                else
                {
                    walker ??= new CodeWalker(parser.Module!);
                    var sink = default(EmptySink);
                    foreach (int function in batch)
                    {
                        walker.Body(function, ref sink, _cancellationToken, _poll);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                Cancel();
            }
            catch (Exception)
            {
                // Compiling the whole module, at the end, meets it again and reports it.
                walker = null;
                lock (_gate)
                {
                    _failed = true;
                }
            }

            lock (_gate)
            {
                if (parse)
                {
                    (_parsing, _parsed, _parsedAll, _needed) = (false, length, all, parser.Needed);
                }
                else if (walker is not null && !_closed)
                {
                    _walkers.Push(walker);
                }
            }
        }

        Complete();
    }

    private void Found(int function, int length)
    {
        lock (_gate)
        {
            if (_closed)
            {
                return;
            }

            _threads = ModuleValidator.Threads(_parser!.CodeSize);
            _ready.Enqueue((function, length));

            // One more worker for each chunk's worth that is waiting.
            if ((_readyBytes += length) >= ModuleValidator.ChunkBytes)
            {
                Start();
            }
        }
    }

    // No other worker is left, and none will start.
    private void Complete()
    {
        StreamingParser? parser;
        byte[] bytes;
        int length;
        bool failed;
        lock (_gate)
        {
            (parser, bytes, length, failed) = (_parser, _bytes, _length, _failed);
            Release();
        }

        _registration.Dispose();
        try
        {
            Poll();
            _cancellationToken.ThrowIfCancellationRequested();

            // The module keeps an array of exactly its own length.
            if (bytes.Length != length)
            {
                bytes = bytes.AsSpan(0, length).ToArray();
            }

            _result.TrySetResult(Assemble(failed ? null : parser, bytes));
        }
        catch (OperationCanceledException)
        {
            _result.TrySetCanceled(_cancellationToken);
        }
        catch (OutOfMemoryException)
        {
            _result.TrySetException(WasmModule.OutOfMemory());
        }
        catch (Exception error)
        {
            _result.TrySetException(error);
        }
    }

    private WasmModule Assemble(StreamingParser? parser, byte[] bytes)
    {
        if (parser is not null)
        {
            try
            {
                ModuleData data = parser.Finish(bytes.Length);
                data.Bytes = bytes;
                return new WasmModule(data);
            }
            catch (WasmCompileException)
            {
                // Reported below, as for the whole module.
            }
        }

        CompiledWhole = true;
        return WasmModule.Build(bytes, _limits, _features, _cancellationToken, _poll);
    }
}

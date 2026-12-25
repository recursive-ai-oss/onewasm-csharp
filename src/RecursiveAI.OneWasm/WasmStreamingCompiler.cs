using System.Runtime.ExceptionServices;
using RecursiveAI.OneWasm.Binary;
using RecursiveAI.OneWasm.Validation;

namespace RecursiveAI.OneWasm;

/// <summary>
/// Compiles one module while its bytes arrive: <see cref="Append"/> each piece as it comes, then
/// <see cref="FinishAsync"/>. Function bodies are validated as they become whole, on the thread pool and on no more
/// threads than <see cref="WasmModule.Compile"/> uses, so a large module is ready soon after its last byte. The
/// module and the errors are those of <see cref="WasmModule.Compile"/> on all the bytes; errors are reported at the
/// end, except a module larger than <see cref="WasmLimits.MaxModuleSize"/>. No thread waits for bytes.
/// All background compiles of the process, this one, <see cref="WasmModule.CompileAsync(ReadOnlyMemory{byte}, WasmLimits?, CancellationToken)"/>
/// and those of scripts, share a few threads. One script engine, or all C# callers together, gets at most four,
/// one fewer than the processors where that is less, and at least one; one thread more serves only an engine, or
/// the C# callers, that has none. So a module may wait for others.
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

    /// <summary>
    /// Whether a turn would find nothing to do, now or later: asked of a compile that has turns waiting, which only
    /// being given up or refused closes. Read without the lock, so it may be late.
    /// </summary>
    internal bool Closed => Volatile.Read(ref _closed);

    // Something is wrong with the module; compiling it whole, at the end, says what.
    private bool _failed;

    // Workers take turns at reading sections, one at a time, and validate the bodies that reading finds.
    private StreamingParser? _parser;
    private bool _parsing;
    private int _parsed;
    private int _needed = 8;
    private bool _parsedAll;
    private Queue<(int Function, int Length)> _ready = new();
    private Stack<Validator> _idle = new();
    private Stack<Validator> _paused = new();
    private long _readyBytes;

    // Set when the bytes are all there and are compiled as Compile does: every section, then every body. A
    // streamed module comes to this after any error, so that the error is Compile's.
    private bool _whole;
    private ModuleData? _module;

    // The first function known not to validate, and why. Nothing after it needs to be looked at.
    private int _failedAt = int.MaxValue;
    private ExceptionDispatchInfo? _error;

    private readonly CompileOwner _owner;

    // Its number among its owner's compiles, in the order they were made.
    private readonly long _number;

    // How far a compile with few bytes gets ahead, counted in compiles.
    internal const int HeadStart = 256;

    /// <summary>
    /// Where the compile stands among its owner's, lowest first. It is the oldest first, except that one with few
    /// bytes, which takes little time, goes ahead of those with many that were made less than
    /// <see cref="HeadStart"/> compiles before it. The lead is bounded so that every compile has its turn however
    /// many small ones follow. Only those with work that can be done now are waiting, so a stream whose bytes are
    /// still to come holds up none.
    /// </summary>
    internal long Priority => Volatile.Read(ref _length) <= ModuleValidator.ChunkBytes ? _number : _number + HeadStart;

    // Asked before bytes are kept; false refuses the module.
    private readonly Func<int, bool>? _admit;

    // Some of a module's functions on the way through a walker, which may stop inside one.
    private sealed class Validator(ModuleData module)
    {
        public CodeWalker Walker = new(module);
        public readonly List<int> Batch = [];
        public int Next;
    }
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
        CompileOwner? owner = null, Func<int, bool>? admit = null, CancellationToken cancellationToken = default)
    {
        _owner = owner ?? CompileOwner.Host;
        _number = Interlocked.Increment(ref _owner.Made);
        _admit = admit;
        _abandoned = abandoned;
        _poll = Poll;
        _limits = limits ?? WasmLimits.Default;
        _features = features;
        _cancellationToken = cancellationToken;
        _parser = new StreamingParser(_limits, features, _poll, cancellationToken);
        _registration = cancellationToken.UnsafeRegister(static self => ((WasmStreamingCompiler)self!).Cancel(), this);
    }

    /// <summary>
    /// Compiles bytes that are all there, which the module keeps: the same result as
    /// <see cref="WasmModule.Compile"/>, on the threads all background compiles share.
    /// </summary>
    internal static Task<WasmModule> CompileOwnedAsync(
        byte[] bytes, WasmLimits limits, WasmFeatures features, CancellationToken cancellationToken,
        Func<bool>? abandoned = null, CompileOwner? owner = null, Action<WasmStreamingCompiler>? made = null)
    {
        var compiler = new WasmStreamingCompiler(limits, features, abandoned, owner, cancellationToken: cancellationToken);
        made?.Invoke(compiler);
        compiler.StartWhole(bytes);
        return compiler.Completion;
    }

    private void StartWhole(byte[] bytes)
    {
        lock (_gate)
        {
            if (_closed)
            {
                return;
            }

            if (bytes.Length <= _limits.MaxModuleSize)
            {
                (_bytes, _length, _finished, _whole, _parser) = (bytes, bytes.Length, true, true, null);
                Start();
                return;
            }

            Release();
        }

        _registration.Dispose();
        _result.TrySetException(TooLarge());
    }

    private WasmLimitException TooLarge() =>
        new(WasmLimitKind.ModuleSize, $"The module is larger than {_limits.MaxModuleSize} bytes.");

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

            if (_admit?.Invoke(bytes.Length) == false)
            {
                error = new WasmLimitException(WasmLimitKind.Memory, "Too many bytes are waiting to be compiled.");
            }
            else if (bytes.Length <= _limits.MaxModuleSize - _length)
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
                error = TooLarge();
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
        _module = null;
        _ready = new();
        _idle = new();
        _paused = new();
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
            CompileScheduler.Add(_owner, this);
        }
    }

    /// <summary>
    /// One of the compile's workers does a little work: reads the sections there are bytes for, or validates for
    /// a few milliseconds. False ends the worker. Only <see cref="CompileScheduler"/> calls this.
    /// </summary>
    internal bool Turn()
    {
        if (_cancelled || _abandoned?.Invoke() == true)
        {
            Cancel();
        }

        StreamingParser? parser;
        Validator? validator = null;
        byte[] bytes;
        int length;
        bool all;
        bool whole;
        bool parse;
        lock (_gate)
        {
            (parser, bytes, length, all, whole) = (_parser, _bytes, _length, _finished, _whole);
            parse = !_closed && !_failed && !_parsing
                && (whole ? _module is null && _error is null : (length != _parsed && length >= _needed) || (all && !_parsedAll));
            if (parse)
            {
                _parsing = true;
            }
            else if (!_closed && !_failed && (_paused.Count > 0 || _ready.Count > 0))
            {
                if (!_paused.TryPop(out validator))
                {
                    if (!_idle.TryPop(out validator))
                    {
                        validator = new Validator(whole ? _module! : parser!.Module!);
                    }

                    validator.Batch.Clear();
                    validator.Next = 0;
                    for (int size = 0; size < ModuleValidator.ChunkBytes && _ready.TryDequeue(out (int Function, int Length) next); size += next.Length)
                    {
                        _readyBytes -= next.Length;
                        validator.Batch.Add(next.Function);
                    }
                }
            }
            else
            {
                // The last one to leave a finished module makes the result.
                if (--_workers > 0 || !_finished || _closed)
                {
                    return false;
                }

                if (_failed)
                {
                    StartOver();
                    return true;
                }

                _closed = true;
            }
        }

        if (validator is not null)
        {
            Validate(validator);
        }
        else if (parse)
        {
            Parse(parser, bytes, length, all, whole);
        }
        else
        {
            return Complete();
        }

        return true;
    }

    // Under the lock, with no other worker left: the whole bytes are compiled, and the error is reported as Compile
    // reports it.
    private void StartOver()
    {
        CompiledWhole = true;
        (_failed, _closed, _whole, _parser, _module, _workers, _threads) = (false, false, true, null, null, 1, 1);
        _ready = new();
        _idle = new();
        _paused = new();
    }

    private void Parse(StreamingParser? parser, byte[] bytes, int length, bool all, bool whole)
    {
        try
        {
            if (whole)
            {
                // The module keeps an array of exactly its own length.
                if (bytes.Length != length)
                {
                    bytes = bytes.AsSpan(0, length).ToArray();
                }

                Parsed(bytes, ModuleParser.Parse(bytes, _limits, _features, _cancellationToken, _poll));
            }
            else
            {
                parser!.Advance(bytes, length, Found, _cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
            Cancel();
        }
        catch (Exception error) when (whole)
        {
            Fail(error);
        }
        catch (Exception)
        {
            // Compiling the whole module, at the end, meets it again and reports it.
            lock (_gate)
            {
                _failed = true;
            }
        }

        lock (_gate)
        {
            _parsing = false;
            if (!whole)
            {
                (_parsed, _parsedAll, _needed) = (length, all, parser!.Needed);
            }
        }
    }

    // Every section of the whole module is read: its bodies are what is left.
    private void Parsed(byte[] bytes, ModuleData module)
    {
        lock (_gate)
        {
            if (_closed)
            {
                return;
            }

            (_bytes, _module) = (bytes, module);
            long code = 0;
            for (int i = 0; i < module.Bodies.Length; i++)
            {
                _ready.Enqueue((module.ImportedFunctionCount + i, module.Bodies[i].Length));
                code += module.Bodies[i].Length;
            }

            _threads = ModuleValidator.Threads(code);
            for (long i = 1; i < Math.Min(_threads, code / ModuleValidator.ChunkBytes); i++)
            {
                Start();
            }
        }
    }

    private void Validate(Validator validator)
    {
        int function = 0;
        bool paused = false;
        try
        {
            var sink = default(EmptySink);
            for (; validator.Next < validator.Batch.Count; validator.Next++)
            {
                function = validator.Batch[validator.Next];
                if (function > Volatile.Read(ref _failedAt))
                {
                    return;
                }

                if (!validator.Walker.InBody)
                {
                    validator.Walker.EnterPausing(function, ref sink, _poll, _cancellationToken);
                }

                if (!validator.Walker.Run(ref sink))
                {
                    paused = true;
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            Cancel();
            return;
        }
        catch (Exception error)
        {
            // The walker is left in mid-body and is not used again.
            if (_whole)
            {
                Fail(error, function);
            }
            else
            {
                lock (_gate)
                {
                    _failed = true;
                }
            }

            return;
        }

        lock (_gate)
        {
            if (!_closed && !_failed)
            {
                (paused ? _paused : _idle).Push(validator);
            }
        }
    }

    // An error in the sections ends the compile; one in a body leaves the earlier bodies to be looked at.
    private void Fail(Exception error, int function = -1)
    {
        lock (_gate)
        {
            if (function < _failedAt)
            {
                _failedAt = function;
                _error = ExceptionDispatchInfo.Capture(error);
            }
        }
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

    // No other worker is left, and none will start. True when the module has to be compiled whole after all, by
    // the same worker.
    private bool Complete()
    {
        StreamingParser? parser;
        ModuleData? module;
        byte[] bytes;
        int length;
        lock (_gate)
        {
            (parser, module, bytes, length) = (_parser, _module, _bytes, _length);
        }

        try
        {
            Poll();
            _cancellationToken.ThrowIfCancellationRequested();
            _error?.Throw();

            if (module is null)
            {
                // The module keeps an array of exactly its own length.
                if (bytes.Length != length)
                {
                    bytes = bytes.AsSpan(0, length).ToArray();
                }

                try
                {
                    module = parser!.Finish(bytes.Length);
                    module.Bytes = bytes;
                }
                catch (WasmCompileException)
                {
                    lock (_gate)
                    {
                        if (!_cancelled)
                        {
                            (_bytes, _length) = (bytes, bytes.Length);
                            StartOver();
                            return true;
                        }
                    }

                    throw new OperationCanceledException();
                }
            }

            _result.TrySetResult(new WasmModule(module));
        }
        catch (OperationCanceledException)
        {
            _result.TrySetCanceled(_cancellationToken.IsCancellationRequested ? _cancellationToken : new CancellationToken(true));
        }
        catch (OutOfMemoryException)
        {
            _result.TrySetException(WasmModule.OutOfMemory());
        }
        catch (Exception error)
        {
            _result.TrySetException(error);
        }

        lock (_gate)
        {
            Release();
        }

        _registration.Dispose();
        return false;
    }
}

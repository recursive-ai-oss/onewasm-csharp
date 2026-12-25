using System.Collections.Concurrent;
using RecursiveAI.OneEcma;
using RecursiveAI.OneWasm.Validation;

namespace RecursiveAI.OneWasm.JavaScript;

/// <summary>What one engine's background compiles share, whatever realm asked for them.</summary>
internal sealed class EngineCompiles(WasmLimits limits)
{
    /// <summary>Whose turns the engine's compiles take.</summary>
    public CompileOwner Owner { get; } = new();

    public CompileBytes Bytes { get; } = new(Math.Min(2L * limits.MaxModuleSize, limits.MaxStoreBytes));

    // The outcomes that work which ends by itself has still to give. The engine waits for each, so each must be
    // there when its work ends: the work holds it weakly, so that a dropped engine takes it along, and a released
    // realm must not.
    private readonly ConcurrentDictionary<TaskCompletionSource<object>, bool> _due = new();

    public void Keep(TaskCompletionSource<object> outcome)
    {
        _due.TryAdd(outcome, true);
        outcome.Task.ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted(() => _due.TryRemove(outcome, out _));
    }
}

/// <summary>
/// The compiles of one realm, from each call until its promise is dealt with. It lives as long as the realm and is
/// the only thing that holds each outcome for certain: the work on the pool holds it weakly, so that an engine a
/// host drops, or a released realm, can be collected with its promises, and the work then ends.
/// </summary>
internal sealed class PendingCompiles
{
    private readonly HashSet<PendingCompile> _pending = [];
    private readonly Lock _gate = new();

    public void Add(PendingCompile compile)
    {
        lock (_gate)
        {
            _pending.Add(compile);
        }
    }

    public void Remove(PendingCompile compile)
    {
        lock (_gate)
        {
            _pending.Remove(compile);
        }
    }
}

/// <summary>One compile.</summary>
internal sealed class PendingCompile
{
    private readonly PendingCompiles _realm;
    private readonly EngineCompiles _engine;

    public PendingCompile(PendingCompiles pending, EngineCompiles engine, JsRealm realm)
    {
        _realm = pending;
        _engine = engine;
        Charge = new(engine.Bytes, realm, this);
        pending.Add(this);
    }

    // The WasmModule, the WasmException that says why there is none, or what says nothing is to be settled.
    public TaskCompletionSource<object> Outcome { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // Apart from this object, so that the compiler can ask for room without holding the outcome.
    public CompileCharge Charge { get; }

    /// <summary>What gives the bytes back if the realm's compiles are cancelled.</summary>
    public CancellationTokenRegistration OnCancel { get; set; }

    // Work that ends by itself has been given the compile: all the bytes are there.
    public void Expect()
    {
        Charge.Expected = true;
        _engine.Keep(Outcome);
    }

    // Called on the engine's thread, as the promise is dealt with or can no longer be.
    public void Release()
    {
        OnCancel.Dispose();
        Charge.Release();
        _realm.Remove(this);
    }
}

/// <summary>
/// The module bytes an engine's unfinished compiles hold, which are bounded so that a page cannot queue up all of
/// memory. Bytes are added and given back on the engine's thread, as the calls and the promises come, so that a
/// replay refuses what the run refused.
/// </summary>
internal sealed class CompileBytes(long most)
{
    private readonly HashSet<CompileCharge> _charges = [];
    private readonly Lock _gate = new();
    private long _held;

    public long Held
    {
        get
        {
            lock (_gate)
            {
                return _held;
            }
        }
    }

    // Never refuses the only compile that holds anything: the module size limit bounds that one.
    public bool TryAdd(CompileCharge charge, long bytes, long own)
    {
        if (Add(charge, bytes, own, out long excess))
        {
            return true;
        }

        DropLost(charge);
        if (Add(charge, bytes, own, out excess))
        {
            return true;
        }

        // A stopped run drops what would have dealt with a promise, and only the collector can say so. It is asked
        // when compiles that have ended hold enough to matter, once for each, so that refused calls cannot make it
        // work without end.
        CompileCharge[] ended;
        lock (_gate)
        {
            ended = [.. _charges.Where(c => c != charge && !c.LookedFor && c.Ended)];
            if (ended.Sum(c => c.Own) < Math.Max(excess, most / 16))
            {
                return false;
            }

            foreach (CompileCharge one in ended)
            {
                one.LookedFor = true;
            }
        }

        GC.Collect();
        DropLost(charge);
        return Add(charge, bytes, own, out _);
    }

    private bool Add(CompileCharge charge, long bytes, long own, out long excess)
    {
        lock (_gate)
        {
            excess = _held + bytes - most;
            if (_held > own && excess > 0)
            {
                return false;
            }

            _charges.Add(charge);
            charge.Own += bytes;
            _held += bytes;
            return true;
        }
    }

    // Compiles whose promises nothing will deal with any more hold bytes that are counted no longer. Not under the
    // lock: letting one go waits for a cancellation callback that may want it.
    private void DropLost(CompileCharge asking)
    {
        CompileCharge[] lost;
        lock (_gate)
        {
            lost = [.. _charges.Where(c => c != asking && c.Lost)];
        }

        foreach (CompileCharge charge in lost)
        {
            charge.Drop();
        }
    }

    public void Remove(CompileCharge charge)
    {
        lock (_gate)
        {
            if (_charges.Remove(charge))
            {
                _held -= charge.Own;
            }
        }
    }
}

/// <summary>One compile's share of <see cref="CompileBytes"/>.</summary>
internal sealed class CompileCharge(CompileBytes engine, JsRealm realm, PendingCompile compile)
{
    // What a compile costs beside its bytes, so that very many small ones are bounded too.
    private const int Overhead = 4096;

    private readonly WeakReference<JsRealm> _realm = new(realm);

    // Weakly: the compile running on the pool holds this object, and must not hold the outcome through it.
    private readonly WeakReference<PendingCompile> _compile = new(compile);
    private WeakReference<Func<object, JsValue>>? _completion;
    private volatile bool _released;

    // Weakly: a stream that never ends must not be held by this.
    private WeakReference<WasmStreamingCompiler>? _compiler;

    // Changed by CompileBytes, under its lock.
    public long Own { get; set; }

    public bool LookedFor { get; set; }

    /// <summary>Whether the compile ends by itself, and its promise is then dealt with.</summary>
    public bool Expected { get; set; }

    /// <summary>Whether the compile has its outcome, so that only the promise is left to deal with.</summary>
    public bool Ended => !_compile.TryGetTarget(out PendingCompile? pending) || pending.Outcome.Task.IsCompleted;

    /// <summary>
    /// Whether nothing will deal with the promise: what was to do it has been dropped, or the realm is released.
    /// </summary>
    public bool Lost => RealmReleased || (_completion is not null && !_completion.TryGetTarget(out _));

    public bool RealmReleased => !_realm.TryGetTarget(out JsRealm? owner) || owner.IsReleased;

    /// <summary>
    /// Takes note of what deals with the promise. Only whoever is going to call it may keep it: once it is
    /// collected the compile is lost.
    /// </summary>
    public void Watch(Func<object, JsValue> completion) => _completion = new(completion);

    // Asked on the engine's thread.
    public bool TryAdd(int bytes) => _released || engine.TryAdd(this, Own == 0 ? bytes + (long)Overhead : bytes, Own);

    public void Release()
    {
        _released = true;
        engine.Remove(this);
    }

    /// <summary>Takes note of what compiles, so that it can be stopped.</summary>
    public void Compiles(WasmStreamingCompiler compiler) => _compiler = new(compiler);

    // Gives up a lost compile altogether.
    public void Drop()
    {
        // One that would end by itself may wait long for its turn, its bytes held. Its outcome still comes, as the
        // engine expects. A stream that has not ended is left to be collected with its realm.
        if (Expected && _compiler is not null && _compiler.TryGetTarget(out WasmStreamingCompiler? compiler))
        {
            compiler.Cancel();
        }

        if (_compile.TryGetTarget(out PendingCompile? pending))
        {
            pending.Release();
        }
        else
        {
            Release();
        }
    }
}

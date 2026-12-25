using RecursiveAI.OneEcma;
using RecursiveAI.OneWasm.Validation;

namespace RecursiveAI.OneWasm.JavaScript;

/// <summary>What one engine's background compiles share, whatever realm asked for them.</summary>
internal sealed class EngineCompiles(WasmLimits limits)
{
    /// <summary>Whose turns the engine's compiles take.</summary>
    public CompileOwner Owner { get; } = new();

    public CompileBytes Bytes { get; } = new(Math.Min(2L * limits.MaxModuleSize, limits.MaxStoreBytes));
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

    public PendingCompile(PendingCompiles pending, EngineCompiles engine, JsRealm realm)
    {
        _realm = pending;
        Charge = new(engine.Bytes, realm);
        pending.Add(this);
    }

    // The WasmModule, the WasmException that says why there is none, or what says nothing is to be settled.
    public TaskCompletionSource<object> Outcome { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // Apart from this object, so that the compiler can ask for room without holding the outcome.
    public CompileCharge Charge { get; }

    /// <summary>What gives the bytes back if the realm's compiles are cancelled.</summary>
    public CancellationTokenRegistration OnCancel { get; set; }

    // Called on the engine's thread, as the promise is dealt with.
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
        lock (_gate)
        {
            if (_held > own && _held + bytes > most)
            {
                // A released realm never hears of its compiles again, so what they held is counted no longer.
                foreach (CompileCharge gone in _charges.Where(c => c != charge && c.RealmReleased).ToArray())
                {
                    _charges.Remove(gone);
                    _held -= gone.Own;
                }

                if (_held > own && _held + bytes > most)
                {
                    return false;
                }
            }

            _charges.Add(charge);
            charge.Own += bytes;
            _held += bytes;
            return true;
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
internal sealed class CompileCharge(CompileBytes engine, JsRealm realm)
{
    // What a compile costs beside its bytes, so that very many small ones are bounded too.
    private const int Overhead = 4096;

    private readonly WeakReference<JsRealm> _realm = new(realm);
    private volatile bool _released;

    // Changed by CompileBytes, under its lock.
    public long Own { get; set; }

    public bool RealmReleased => !_realm.TryGetTarget(out JsRealm? owner) || owner.IsReleased;

    // Asked on the engine's thread.
    public bool TryAdd(int bytes) => _released || engine.TryAdd(this, Own == 0 ? bytes + (long)Overhead : bytes, Own);

    public void Release()
    {
        _released = true;
        engine.Remove(this);
    }
}

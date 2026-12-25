using System.Runtime.InteropServices;

namespace RecursiveAI.OneWasm.Runtime;

/// <summary>
/// Charges collected objects to a store without tracking each one. Bytes are taken from the account before an
/// object is made. Which of them are still in use is measured by sampling: about one object in each interval
/// of allocated bytes is remembered weakly and stands for the whole interval, and an object as large as the
/// interval stands for itself. What the sampled objects that have been collected stood for is given back. The
/// intervals are random, so that a module cannot arrange which of its objects are sampled.
/// </summary>
internal sealed class ObjectHeap
{
    private readonly Account _account;
    private readonly long _interval;
    private readonly long _chunk;
    private List<(GCHandle Handle, long Bytes)> _samples = [];

    // Taken from the account, of which _unused is not yet given to an object.
    private long _charged;
    private long _unused;
    private long _untilSample;

    // Since the last look at the samples.
    private long _added;
    private long _live;

    public ObjectHeap(Account account, long limit)
    {
        _account = account;
        _interval = Math.Clamp(limit / 4096, 64, 32 << 10);
        _chunk = Math.Clamp(limit / 256, 64, 64 << 10);
        _untilSample = NextInterval();
        account.Census = Census;
    }

    ~ObjectHeap()
    {
        foreach ((GCHandle handle, _) in _samples)
        {
            handle.Free();
        }
    }

    private const long MeterStep = 64 << 10;

    // What the account's meter has been told of and no object has used yet.
    private long _metered;

    /// <summary>Charges an object about to be made.</summary>
    /// <exception cref="WasmLimitException">The store's memory limit is reached.</exception>
    public void Charge(long bytes)
    {
        if (bytes > _unused)
        {
            Refill(bytes);
        }

        if (_account.Meter is { } meter)
        {
            // In steps, and by what is asked for alone: what the collector gives back must not change the calls.
            if (bytes > _metered)
            {
                long step = Math.Max(bytes - _metered, MeterStep);
                meter(step);
                _metered += step;
            }

            _metered -= bytes;
        }

        _unused -= bytes;
    }

    /// <summary>Notes an object that <see cref="Charge"/> was called for.</summary>
    public void Track(object made, long bytes)
    {
        if (bytes >= _interval)
        {
            _samples.Add((GCHandle.Alloc(made, GCHandleType.Weak), bytes));
        }
        else if ((_untilSample -= bytes) <= 0)
        {
            _untilSample += NextInterval();
            _samples.Add((GCHandle.Alloc(made, GCHandleType.Weak), _interval));
        }
    }

    // Random only to be unpredictable; nothing a program computes depends on it.
#pragma warning disable CA5394
    private long NextInterval() => Random.Shared.NextInt64(_interval / 2, _interval + (_interval / 2));
#pragma warning restore CA5394

    private void Refill(long bytes)
    {
        // Objects the collector has already taken are given back now and then, without forcing a collection.
        if (_added >= Math.Max(32 << 20, _live))
        {
            Census();
        }

        long needed = bytes - _unused;
        long taken = Math.Max(needed, _chunk);
        if (!_account.TryAdd(taken))
        {
            taken = needed;
            if (!_account.TryAdd(taken))
            {
                throw new WasmLimitException(WasmLimitKind.Memory, "The store's memory limit is reached.");
            }
        }

        _charged += taken;
        _unused += taken;
        _added += taken;
    }

    private void Census()
    {
        long live = 0;
        int kept = 0;
        for (int i = 0; i < _samples.Count; i++)
        {
            (GCHandle handle, long bytes) = _samples[i];
            if (handle.Target is null)
            {
                handle.Free();
            }
            else
            {
                live += bytes;
                _samples[kept++] = (handle, bytes);
            }
        }

        _samples.RemoveRange(kept, _samples.Count - kept);

        // The estimate may not exceed what was charged by much, and never goes below what is not yet used.
        live = Math.Min(live, _charged - _unused);
        _account.Remove(_charged - _unused - live);
        _charged = live + _unused;
        _live = live;
        _added = 0;
    }
}

using System.Diagnostics;

namespace RecursiveAI.OneWasm.Runtime;

/// <summary>The bytes charged to a store. It is apart from the store so that a finalizer does not keep that alive.</summary>
internal sealed class Account(long limit, bool collects = true)
{
    private const long LargeArray = 128 << 20;

    private long _bytes;

    // Since the last full collection: the bytes added, and when it was.
    private long _added;
    private long _collectedAt;

    // Bytes of memory arrays replaced by growth since the last collection forced for them.
    private long _replaced;

    public long Bytes => Interlocked.Read(ref _bytes);

    // A memory that grows gets a new array, and the old one is garbage that the charge no longer covers. The
    // collector takes its time with arrays this large, so growth in a loop piles them up far past the limit: they are
    // collected before the next is allocated once half the limit (64 MiB at least) has been replaced, and each time
    // among large ones, where copying costs as much as a collection. A large array that grows by a sixteenth or more
    // can only do so a few times, and then the memory is also given back to the system, without which the old arrays
    // still count against the process; that is too slow to do for every page of growth in small steps.
    public void Replacing(long bytes, long grownBytes)
    {
        if (_replaced > Math.Max(limit / 2, 64 << 20) || (bytes >= LargeArray && _replaced >= LargeArray))
        {
            if (bytes >= LargeArray && grownBytes - bytes >= bytes / 16)
            {
                GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            }
            else
            {
                GC.Collect();
            }

            _replaced = 0;
        }

        _replaced += bytes;
    }

    public Action? Census { get; set; }

    public bool TryAdd(long bytes)
    {
        if (bytes > limit)
        {
            return false;
        }

        if (Interlocked.Add(ref _bytes, bytes) <= limit)
        {
            _added += bytes;
            return true;
        }

        if (!collects)
        {
            Interlocked.Add(ref _bytes, -bytes);
            return false;
        }

        // A full collection is slow and a module can ask again and again, so it is not repeated until there is
        // new allocation that could have become garbage, or some time has passed.
        if (_collectedAt != 0 && _added < Math.Min(limit / 16, 64 << 20)
            && Stopwatch.GetElapsedTime(_collectedAt) < TimeSpan.FromSeconds(1))
        {
            Interlocked.Add(ref _bytes, -bytes);
            return false;
        }

        // What is no longer reachable gives its charge back when it is finalized.
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Census?.Invoke();
        _collectedAt = Stopwatch.GetTimestamp();
        _added = 0;
        if (Bytes <= limit)
        {
            _added = bytes;
            return true;
        }

        Interlocked.Add(ref _bytes, -bytes);
        return false;
    }

    /// <summary>Lets the next refusal collect at once, after references have been dropped.</summary>
    public void CollectAgain() => _collectedAt = 0;

    public void Remove(long bytes) => Interlocked.Add(ref _bytes, -bytes);
}

/// <summary>One object's part of the account, given back when the object holding this is collected.</summary>
internal sealed class Charge(Account account)
{
    private long _bytes;

    ~Charge() => account.Remove(_bytes);

    public bool TryResize(long bytes)
    {
        if (bytes > _bytes && !account.TryAdd(bytes - _bytes))
        {
            return false;
        }

        if (bytes < _bytes)
        {
            account.Remove(_bytes - bytes);
        }

        _bytes = bytes;
        return true;
    }

    /// <summary>Adds to the charge, or with a negative number gives some back; false past the limit.</summary>
    public bool TryGrow(long bytes) => TryResize(_bytes + bytes);

    // Says that an array is about to be replaced by a larger one, with both sizes.
    public void Replacing(long bytes, long grownBytes) => account.Replacing(bytes, grownBytes);

    public void Grow(long bytes)
    {
        if (!TryResize(_bytes + bytes))
        {
            throw new WasmLimitException(WasmLimitKind.Memory, "The store's memory limit is reached.");
        }
    }
}

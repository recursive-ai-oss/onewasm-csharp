namespace RecursiveAI.OneWasm.Runtime;

/// <summary>The bytes charged to a store. It is apart from the store so that a finalizer does not keep that alive.</summary>
internal sealed class Account(long limit)
{
    private long _bytes;

    public long Bytes => Interlocked.Read(ref _bytes);

    /// <summary>Adds bytes if the limit allows it, collecting garbage before refusing.</summary>
    public bool TryAdd(long bytes)
    {
        if (bytes > limit)
        {
            return false;
        }

        if (Interlocked.Add(ref _bytes, bytes) <= limit)
        {
            return true;
        }

        // What is no longer reachable gives its charge back when it is finalized.
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        if (Bytes <= limit)
        {
            return true;
        }

        Interlocked.Add(ref _bytes, -bytes);
        return false;
    }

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

    public void Grow(long bytes)
    {
        if (!TryResize(_bytes + bytes))
        {
            throw new WasmLimitException(WasmLimitKind.Memory, "The store's memory limit is reached.");
        }
    }
}

using RecursiveAI.OneWasm.Runtime;

namespace RecursiveAI.OneWasm;

/// <summary>
/// The bytes of a shared memory and the threads waiting on them (threads proposal). Unlike a
/// <see cref="WasmMemory"/> it belongs to no store and may be used from any thread: give it to another store's
/// <see cref="WasmStore.ImportMemory"/> to share it.
/// <para>
/// It never moves. One array is reserved when it is made, as long as it may ever become: up to the declared
/// maximum, but no more than an array can hold (just under 2 GiB). Untouched pages of it take no physical memory,
/// though the system and the heap's limit count them. So the reservation is smaller when the making store has no
/// more room (<see cref="WasmLimits.MaxSharedMemoryReserve"/>), when all stores together have none
/// (<see cref="MaxProcessReserve"/>), or when it would leave less than a quarter of the memory available to the
/// process free. Growth past the reservation fails.
/// </para>
/// <para>
/// Each store pays, against its <see cref="WasmLimits.MaxStoreBytes"/>, for the bytes it adds: the making store
/// for the initial size, a growing store for the growth. Sharing costs the receiving store nothing. The charges
/// and the reservation are given back when the shared memory is collected.
/// </para>
/// </summary>
public sealed class WasmSharedMemory
{
    // What all stores together have reserved for shared memories to grow into.
    private static readonly Account Reserved = new(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 4);

    private readonly ulong _maximum;
    private bool _is64;
    private readonly Lock _growing = new();
    private readonly List<(Account Account, Charge Charge)> _payers = [];

    // The threads blocked in a wait, in the order they began; the list is the lock for it.
    private readonly List<Waiter> _waiters = [];

    // Held so that the reservation counts, for its store and for the process, while this lives.
    private readonly (Charge Store, Charge Process) _reservation;

    private int _length;

    private WasmSharedMemory(byte[] bytes, int length, ulong maximum, (Charge, Charge) reservation)
    {
        Bytes = bytes;
        _length = length;
        _maximum = maximum;
        _reservation = reservation;
    }

    /// <summary>
    /// Most bytes of address space that all stores of the process together reserve, beyond their initial sizes,
    /// for shared memories to grow into; one store takes at most half of it. Default: a quarter of the memory
    /// available to the process. A change applies to stores made after it, and takes nothing back.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">Set below 0.</exception>
    public static long MaxProcessReserve
    {
        get => Reserved.Limit;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            Reserved.Limit = value;
        }
    }

    /// <summary>
    /// The whole reservation. Only the first <see cref="Length"/> bytes are the memory; what lies beyond was
    /// never cleared and must not be read.
    /// </summary>
    internal byte[] Bytes { get; }

    /// <summary>The current size in bytes. It only grows.</summary>
    internal int Length => Volatile.Read(ref _length);

    /// <summary>The size in pages.</summary>
    public long PageCount => Length / WasmMemory.PageSize;

    /// <summary>Its current size and declared maximum.</summary>
    public WasmMemoryType Type => new((ulong)PageCount, _maximum) { Shared = true, Is64 = _is64 };

    internal static WasmSharedMemory Create(WasmMemoryType type, Account payer, Account reservations)
    {
        ulong maximum = type.Maximum!.Value;
        long initial = (long)type.Minimum * WasmMemory.PageSize;
        var charge = new Charge(payer);
        if (type.Minimum > WasmMemory.MaxPages || !charge.TryResize(initial))
        {
            throw new WasmLimitException(WasmLimitKind.Memory, "The store's memory limit is reached.");
        }

        // What can be grown into is reserved now, as far as the store, the process and the heap have room.
        long growth = WholePages(Math.Max(0, ((long)Math.Min(maximum, WasmMemory.MaxPages) * WasmMemory.PageSize) - initial));
        growth = WholePages(Math.Clamp(growth, 0, Math.Max(0, Math.Min(reservations.Limit, Reserved.Limit))));

        // The heap holds everything else too, and its limit (a container's, say) counts a reservation in full.
        if (growth > 0 && growth > HeapRoom() - initial)
        {
            Reserved.TryCollect();
            growth = WholePages(Math.Clamp(HeapRoom() - initial, 0, growth));
        }

        Charge mine = Take(reservations, ref growth);
        Charge all = Take(Reserved, ref growth);
        mine.TryResize(growth);

        byte[]? bytes = TryAllocate(initial + growth);
        if (bytes is null && growth > 0)
        {
            // Not a smaller reservation: that would take the last of what is free.
            mine.TryResize(0);
            all.TryResize(0);
            bytes = TryAllocate(initial);
        }

        if (bytes is null)
        {
            charge.TryResize(0);
            throw new WasmLimitException(WasmLimitKind.Memory, "A memory could not be allocated.");
        }

        bytes.AsSpan(0, (int)initial).Clear();
        var memory = new WasmSharedMemory(bytes, (int)initial, maximum, (mine, all)) { _is64 = type.Is64 };
        memory._payers.Add((payer, charge));
        return memory;
    }

    private static long WholePages(long bytes) => bytes - (bytes % WasmMemory.PageSize);

    // What can still be allocated with a quarter of the memory left free.
    private static long HeapRoom()
    {
        long available = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        return available - (available / 4) - GC.GetTotalMemory(forceFullCollection: false);
    }

    // Charges as much of the bytes as the account allows, and lowers them to that.
    private static Charge Take(Account account, ref long bytes)
    {
        var charge = new Charge(account);
        if (!charge.TryResize(bytes))
        {
            bytes = WholePages(Math.Clamp(account.Room, 0, bytes));
            if (!charge.TryResize(bytes))
            {
                bytes = 0;
            }
        }

        return charge;
    }

    // Not cleared by the runtime, which would touch every page of a reused block: cleared by the caller and in
    // Grow, as far as the memory reaches.
    private static byte[]? TryAllocate(long length)
    {
        try
        {
            return GC.AllocateUninitializedArray<byte>((int)length, pinned: true);
        }
        catch (OutOfMemoryException)
        {
            return null;
        }
    }

    // Returns the size in pages before, or -1.
    internal long Grow(long deltaPages, Account payer)
    {
        lock (_growing)
        {
            int length = _length;
            long pages = length / WasmMemory.PageSize;
            if (deltaPages > (Bytes.Length / WasmMemory.PageSize) - pages)
            {
                return -1;
            }

            if (deltaPages != 0)
            {
                int added = (int)(deltaPages * WasmMemory.PageSize);
                Charge? known = _payers.Find(p => p.Account == payer).Charge;
                Charge charge = known ?? new Charge(payer);
                if (!charge.TryGrow(added))
                {
                    return -1;
                }

                if (known is null)
                {
                    _payers.Add((payer, charge));
                }

                // Zeroed before the new length is published, which is what lets another thread reach it.
                Bytes.AsSpan(length, added).Clear();
                Volatile.Write(ref _length, length + added);
            }

            return pages;
        }
    }

    // Starts a wait: null when the value at the address is not the expected one. The comparison and the
    // queuing are one step as far as Notify can tell (threads proposal, "Wait and Notify Operators").
    internal Waiter? Enqueue(int address, int width, ulong expected)
    {
        lock (_waiters)
        {
            if (Atomics.Load(Bytes, address, width) != expected)
            {
                return null;
            }

            var waiter = new Waiter(address);
            _waiters.Add(waiter);
            return waiter;
        }
    }

    // Ends a wait. False when a notify had already taken the waiter.
    internal bool Remove(Waiter waiter)
    {
        lock (_waiters)
        {
            return _waiters.Remove(waiter);
        }
    }

    internal int WaiterCount
    {
        get
        {
            lock (_waiters)
            {
                return _waiters.Count;
            }
        }
    }

    // Wakes up to count of the threads waiting at the address, longest waiting first. Returns how many.
    internal int Notify(int address, uint count)
    {
        int woken = 0;
        lock (_waiters)
        {
            for (int i = 0; i < _waiters.Count && (uint)woken < count;)
            {
                Waiter waiter = _waiters[i];
                if (waiter.Address != address)
                {
                    i++;
                    continue;
                }

                _waiters.RemoveAt(i);
                woken++;
                lock (waiter)
                {
                    waiter.Notified = true;
                    Monitor.Pulse(waiter);
                }
            }
        }

        return woken;
    }

    // One blocked thread. It is its own monitor, so that a notify wakes only those it takes.
    internal sealed class Waiter(int address)
    {
        public int Address { get; } = address;

        public bool Notified { get; set; }
    }
}

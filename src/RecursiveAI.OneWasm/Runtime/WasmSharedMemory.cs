using RecursiveAI.OneWasm.Runtime;

namespace RecursiveAI.OneWasm;

/// <summary>
/// The bytes of a shared memory and the threads waiting on them (threads proposal). Unlike a
/// <see cref="WasmMemory"/> it belongs to no store and may be used from any thread: give it to another store's
/// <see cref="WasmStore.ImportMemory"/> to share it.
/// <para>
/// It never moves. One array is reserved when it is made, as long as it may ever become: the declared maximum,
/// but no more than an array can hold (just under 2 GiB) or than the making store may reserve
/// (<see cref="WasmLimits.MaxSharedMemoryReserve"/>). Untouched pages of it take no physical memory, though
/// the system may count them as committed. Growth past the reservation fails.
/// </para>
/// <para>
/// Each store pays, against its <see cref="WasmLimits.MaxStoreBytes"/>, for the bytes it adds: the making store
/// for the initial size, a growing store for the growth. Sharing costs the receiving store nothing. The charges
/// are given back when the shared memory is collected.
/// </para>
/// </summary>
public sealed class WasmSharedMemory
{
    private readonly ulong _maximum;
    private readonly Lock _growing = new();
    private readonly List<(Account Account, Charge Charge)> _payers = [];

    // The threads blocked in a wait, in the order they began; the list is the lock for it.
    private readonly List<Waiter> _waiters = [];

    // Held so that the reservation counts while this lives.
    private readonly Charge _reservation;

    private int _length;

    private WasmSharedMemory(byte[] bytes, int length, ulong maximum, Charge reservation)
    {
        Bytes = bytes;
        _length = length;
        _maximum = maximum;
        _reservation = reservation;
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
    public WasmMemoryType Type => new((ulong)PageCount, _maximum) { Shared = true };

    internal static WasmSharedMemory Create(WasmMemoryType type, Account payer, Account reservations)
    {
        ulong maximum = type.Maximum!.Value;
        long initial = (long)type.Minimum * WasmMemory.PageSize;
        var charge = new Charge(payer);
        if (type.Minimum > WasmMemory.MaxPages || !charge.TryResize(initial))
        {
            throw new WasmLimitException(WasmLimitKind.Memory, "The store's memory limit is reached.");
        }

        // What can be grown into is reserved now, as far as the store's reservations allow. Asking for all of it
        // first lets the account collect dead memories before it says no.
        long growth = ((long)Math.Min(maximum, WasmMemory.MaxPages) * WasmMemory.PageSize) - initial;
        growth = WholePages(Math.Clamp(growth, 0, Math.Max(0, reservations.Limit)));
        var reservation = new Charge(reservations);
        if (!reservation.TryResize(growth))
        {
            growth = WholePages(Math.Clamp(reservations.Room, 0, growth));
            reservation.TryResize(growth);
        }

        byte[] bytes;
        while (true)
        {
            try
            {
                // Not cleared by the runtime, which would touch every page of a reused block: cleared below
                // and in Grow, as far as the memory reaches.
                bytes = GC.AllocateUninitializedArray<byte>((int)(initial + growth), pinned: true);
                break;
            }
            catch (OutOfMemoryException) when (growth > 0)
            {
                growth = WholePages(growth / 2);
                reservation.TryResize(growth);
            }
            catch (OutOfMemoryException)
            {
                charge.TryResize(0);
                throw new WasmLimitException(WasmLimitKind.Memory, "A memory could not be allocated.");
            }
        }

        bytes.AsSpan(0, (int)initial).Clear();
        var memory = new WasmSharedMemory(bytes, (int)initial, maximum, reservation);
        memory._payers.Add((payer, charge));
        return memory;
    }

    private static long WholePages(long bytes) => bytes - (bytes % WasmMemory.PageSize);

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
                Charge? charge = _payers.Find(p => p.Account == payer).Charge;
                if (charge is null)
                {
                    _payers.Add((payer, charge = new Charge(payer)));
                }

                if (!charge.TryGrow(added))
                {
                    return -1;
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

namespace RecursiveAI.OneWasm;

/// <summary>
/// A linear memory, as one store sees it. Its bytes are little-endian. The bytes of a shared memory are those of
/// its <see cref="Shared"/> object, which other stores may be reading and writing on other threads.
/// </summary>
public sealed class WasmMemory : WasmExtern
{
    /// <summary>Bytes in a page.</summary>
    public const int PageSize = 65536;

    // The most pages an array can hold.
    internal const int MaxPages = 32767;

    // The most room to grow into that a growth leaves.
    private const int MaxSpare = 64 << 20;

    // A growth by the host is not running code, so it has no work to count: it looks for a stop this often.
    private const int BytesPerLook = 16 << 20;

    private readonly ulong? _maximum;
    private readonly Runtime.Charge? _charge;
    // The array of an ordinary memory. Its first Size bytes are the memory; what follows is room to grow into,
    // which nothing writes, so it is still zero when it becomes memory. Every access is checked against Size, not
    // against the array: go through View. The array is charged to the store whole. Empty for a shared memory, so
    // that code written for ordinary memories reaches nothing of it.
    internal byte[] Bytes;
    internal int Size;

    // Growths since Buffer was last read, and how many it takes before a growth leaves spare room again. Reading
    // Buffer copies the memory out of a longer array, so each time that happens the wait doubles.
    private int _quiet;
    private int _patience = 1;

    internal WasmMemory(WasmStore store, byte[] buffer, ulong? maximum, Runtime.Charge charge)
        : base(store)
    {
        Bytes = buffer;
        Size = buffer.Length;
        _maximum = maximum;
        _charge = charge;
    }

    internal WasmMemory(WasmStore store, WasmSharedMemory shared)
        : base(store)
    {
        Bytes = [];
        Shared = shared;
        Is64 = shared.Type.Is64;
    }

    /// <summary>What other stores can share, or null when the memory is not shared.</summary>
    public WasmSharedMemory? Shared { get; }

    // The size in bytes. A shared memory's array is longer than this, and another thread may raise it.
    internal int Length => Shared is null ? Size : Shared.Length;

    // The bytes of an ordinary memory, and nothing of a shared one. Stale after anything that can grow the memory
    // or run the host's code.
    internal Span<byte> View => new(Bytes, 0, Size);

    /// <summary>
    /// Raised after the memory grew, when <see cref="Buffer"/> is already the new array (also for a growth by
    /// zero pages, after which the array may be the same). A shared memory raises it only for growth through this
    /// object, not for another store's.
    /// </summary>
    public event Action<WasmMemory>? Grown;

    internal bool Is64 { get; init; }

    /// <inheritdoc/>
    public override WasmExternType Type => Shared?.Type ?? new WasmMemoryType((ulong)PageCount, _maximum) { Is64 = Is64 };

    /// <summary>The size in pages.</summary>
    public long PageCount => Length / PageSize;

    /// <summary>
    /// The bytes themselves, not a copy; its length is the memory's size. Growing can replace the array, so do not
    /// keep it across a call into WebAssembly or out to a host function.
    /// <para>A growth may leave room to grow into after the memory. The first read after such a growth moves the
    /// memory to an array of exactly its size, which copies it and makes a span taken before stale; later growths
    /// then leave no such room for a while. For a large memory, the first read after any growth calls
    /// <see cref="WasmStore.Checkpoint"/> as such a copy would. Use <see cref="Span"/> where a span is enough: it
    /// never copies.</para>
    /// <para>While <see cref="WasmStore.Checkpoint"/> runs the memory is never moved: where there is room after it,
    /// this is then a copy of the memory, and what is written to the copy is lost.</para>
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// The memory is shared: its array is longer than the memory. Use <see cref="Span"/>.
    /// </exception>
    /// <exception cref="WasmLimitException">There is no room for the copy.</exception>
    public byte[] Buffer
    {
        get
        {
            if (Shared is not null)
            {
                throw new InvalidOperationException("A shared memory's array is longer than the memory; use Span.");
            }

            // While Checkpoint runs, whoever called it holds the array, so it cannot be moved.
            if (Store.Looking)
            {
                return Bytes.Length == Size ? Bytes : Snapshot();
            }

            // The first read since a growth looks for a stop as a copy would, whether or not there is one to make:
            // that depends on the room there was, and a replay has to make the same calls.
            if (_quiet != 0)
            {
                if (Bytes.Length == Size)
                {
                    Copy(default, default, Size, running: false);
                }
                else
                {
                    Trim();
                }

                _quiet = 0;
            }

            return Bytes;
        }
    }

    /// <summary>
    /// The bytes as they are now, for a shared memory too. Growth is not seen by a span already taken, and accesses
    /// to a shared memory here are not atomic.
    /// </summary>
    public Span<byte> Span => Shared is null ? View : Shared.Bytes.AsSpan(0, Shared.Length);

    /// <summary>
    /// Adds zeroed pages. Just under 2 GiB is the most a memory can hold, whatever maximum it declares; a shared
    /// memory can grow no further than what was reserved for it (see <see cref="WasmSharedMemory"/>).
    /// <para>From its second growth an ordinary memory may be given room to grow into: up to an eighth of its size,
    /// 64 MiB at most, less or none near <see cref="WasmLimits.MaxStoreBytes"/> or a limit on the .NET heap, and
    /// charged to the store like the memory itself. A large growth calls <see cref="WasmStore.Checkpoint"/> on the
    /// way; if that throws, the memory is left as it was.</para>
    /// </summary>
    /// <returns>The size in pages before, or -1 when the maximum or a limit does not allow it.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="deltaPages"/> is negative.</exception>
    /// <exception cref="InvalidOperationException">
    /// The memory is not shared and <see cref="WasmStore.Checkpoint"/> is running.
    /// </exception>
    public long Grow(long deltaPages) => Grow(deltaPages, running: false);

    // Running: by the instruction memory.grow, which is charged work for the new size, spread over the steps of the
    // copy. The charge is the same whether or not anything is copied.
    internal long Grow(long deltaPages, bool running)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(deltaPages);
        if (Shared is not null)
        {
            long before = Shared.Grow(deltaPages, Store.Account);
            if (before >= 0)
            {
                Grown?.Invoke(this);
            }

            return before;
        }

        // What called Checkpoint may be in the middle of a growth, or using the array.
        if (Store.Looking)
        {
            throw new InvalidOperationException("A memory cannot be grown inside Checkpoint.");
        }

        long pages = PageCount;
        if (deltaPages > (long)Math.Min(_maximum ?? MaxPages, MaxPages) - pages)
        {
            // A module can ask again and again, so asking costs what growing would.
            if (running && deltaPages <= MaxPages - pages)
            {
                Store.Count(Runtime.Work.ForBytes((pages + deltaPages) * PageSize));
            }

            return -1;
        }

        if (deltaPages != 0)
        {
            int size = (int)((pages + deltaPages) * PageSize);

            // A budget that does not cover the whole growth ends here, before anything is allocated.
            if (running && !Store.Affords(Runtime.Work.ForBytes(size)))
            {
                Store.Count(Runtime.Work.ForBytes(size));
            }

            if (size <= Bytes.Length)
            {
                if (!Claim(size, running))
                {
                    return -1;
                }
            }
            else if (!Move(size, running))
            {
                return -1;
            }

            _quiet = Math.Min(_quiet + 1, int.MaxValue - 1);
        }

        Grown?.Invoke(this);
        return pages;
    }

    // To a longer array, for a memory of so many bytes. False when a limit does not allow it; then, and when the
    // copy is stopped, the memory and its charge stay as they were.
    private bool Move(int size, bool running)
    {
        // The room held for the old array is let go first, so that it never stands in a growth's way.
        _charge!.TryHoldSpare(0);
        bool moved = false;
        try
        {
            moved = _charge.TryResize(size) && TryMove(size, running);
        }
        finally
        {
            if (!moved)
            {
                _charge.TryHoldSpare(Bytes.Length - Size);
            }
        }

        if (moved)
        {
            return true;
        }

        // Refused by a limit or by the heap: the work of it was asked for all the same, or a module could go on
        // asking, and have the garbage collected each time, for nothing.
        if (running)
        {
            Store.Count(Runtime.Work.ForBytes(size));
        }

        return false;
    }

    // With the new size charged already, which this gives back unless the memory moves.
    private bool TryMove(int size, bool running)
    {
        bool moved = false;
        try
        {
            int spare = Spare(size);
            if (spare != 0 && !_charge!.TryHoldSpare(spare))
            {
                spare = 0;
            }

            _charge!.Replacing(Bytes.Length, size);
            byte[] longer;
            try
            {
                longer = new byte[size + spare];
            }
            catch (OutOfMemoryException) when (spare != 0)
            {
                _charge.TryHoldSpare(0);
                longer = new byte[size];
            }

            Copy(Bytes.AsSpan(0, Size), longer, size, running);
            Bytes = longer;
            Size = size;
            moved = true;
            return true;
        }
        catch (OutOfMemoryException)
        {
            return false;
        }
        finally
        {
            if (!moved)
            {
                _charge!.TryResize(Size);
            }
        }
    }

    // Turns room held into memory. The meter is told of it before the copy's work is counted, as for a new array, so
    // that the calls to the host come in the same order whether or not there was room.
    private bool Claim(int size, bool running)
    {
        _charge!.TryHoldSpare(Bytes.Length - size);
        bool claimed = false;
        try
        {
            if (_charge.TryResize(size))
            {
                Copy(default, default, size, running);
                Size = size;
                claimed = true;
            }
        }
        finally
        {
            if (!claimed)
            {
                _charge.TryResize(Size);
                _charge.TryHoldSpare(Bytes.Length - Size);
            }
        }

        if (!claimed && running)
        {
            Store.Count(Runtime.Work.ForBytes(size));
        }

        return claimed;
    }

    // The room to leave after a memory of so many bytes.
    private int Spare(int size)
    {
        if (_quiet < _patience)
        {
            return 0;
        }

        // Where the heap is limited, a memory that is a large part of it leaves the rest of the process its room.
        // (Zero until the first collection.)
        long heap = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        if (heap > 0 && size > heap / 16)
        {
            return 0;
        }

        long most = ((long)Math.Min(_maximum ?? MaxPages, MaxPages) * PageSize) - size;
        long spare = Math.Min(Math.Min(size / 8, MaxSpare), Math.Min(_charge!.Room / 8, most));
        return (int)Math.Max(0, spare / PageSize * PageSize);
    }

    private byte[] Snapshot()
    {
        try
        {
            return View.ToArray();
        }
        catch (OutOfMemoryException)
        {
            throw NoRoomForArray();
        }
    }

    private static WasmLimitException NoRoomForArray() =>
        new(WasmLimitKind.Memory, "There is no memory for an array of the memory's size.");

    // To an array of exactly the memory's size, which giving out the array itself needs.
    private void Trim()
    {
        _patience = Math.Min(_patience * 2, 1 << 30);
        try
        {
            _charge!.Replacing(Bytes.Length, Size);
            var exact = new byte[Size];
            Copy(Bytes.AsSpan(0, Size), exact, Size, running: false);
            Bytes = exact;
            _charge.TryHoldSpare(0);
        }
        catch (OutOfMemoryException)
        {
            throw NoRoomForArray();
        }
    }

    // Copies what there is to copy, a step at a time with a look for a stop before each. The steps cover `size`
    // bytes, so that the looks are the same however little of that is copied.
    private void Copy(ReadOnlySpan<byte> source, Span<byte> target, int size, bool running)
    {
        int step = running ? Runtime.Work.Step<byte>() : BytesPerLook;
        for (int done = 0, length; done < size; done += length)
        {
            length = Math.Min(step, size - done);
            if (running)
            {
                Store.Count(Runtime.Work.ForBytes(length));
            }
            else if (size > BytesPerLook)
            {
                Store.Look();
            }

            if (done < source.Length)
            {
                source.Slice(done, Math.Min(length, source.Length - done)).CopyTo(target[done..]);
            }
        }
    }
}

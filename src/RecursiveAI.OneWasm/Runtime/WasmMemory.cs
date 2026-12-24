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

    private readonly ulong? _maximum;
    private readonly Runtime.Charge? _charge;
    internal byte[] Bytes;

    // The size the interpreter checks accesses against, kept here so that entering a function only loads it. A
    // shared memory that another store grew is larger: an access past this looks again.
    internal ulong Seen;

    internal WasmMemory(WasmStore store, byte[] buffer, ulong? maximum, Runtime.Charge charge)
        : base(store)
    {
        Bytes = buffer;
        Seen = (ulong)buffer.Length;
        _maximum = maximum;
        _charge = charge;
    }

    internal WasmMemory(WasmStore store, WasmSharedMemory shared)
        : base(store)
    {
        Bytes = shared.Bytes;
        Shared = shared;
        Seen = (ulong)shared.Length;
    }

    /// <summary>What other stores can share, or null when the memory is not shared.</summary>
    public WasmSharedMemory? Shared { get; }

    // The size in bytes. A shared memory's array is longer than this, and another thread may raise it.
    internal int Length => Shared is null ? Bytes.Length : Shared.Length;

    /// <summary>
    /// Raised after the memory grew, when <see cref="Buffer"/> is already the new array (also for a growth by
    /// zero pages, after which the array may be the same). A shared memory raises it only for growth through this
    /// object, not for another store's.
    /// </summary>
    public event Action<WasmMemory>? Grown;

    /// <inheritdoc/>
    public override WasmExternType Type => Shared?.Type ?? new WasmMemoryType((ulong)PageCount, _maximum);

    /// <summary>The size in pages.</summary>
    public long PageCount => Length / PageSize;

    /// <summary>
    /// The bytes themselves, not a copy; its length is the memory's size. Growing replaces the array, so do not
    /// keep it across a call into WebAssembly or out to a host function.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// The memory is shared: its array is longer than the memory. Use <see cref="Span"/>.
    /// </exception>
    public byte[] Buffer => Shared is null
        ? Bytes
        : throw new InvalidOperationException("A shared memory's array is longer than the memory; use Span.");

    /// <summary>
    /// The bytes as they are now, for a shared memory too. Growth is not seen by a span already taken, and accesses
    /// to a shared memory here are not atomic.
    /// </summary>
    public Span<byte> Span => Bytes.AsSpan(0, Length);

    /// <summary>
    /// Adds zeroed pages. Just under 2 GiB is the most a memory can hold, whatever maximum it declares; a shared
    /// memory can grow no further than what was reserved for it (see <see cref="WasmSharedMemory"/>).
    /// </summary>
    /// <returns>The size in pages before, or -1 when the maximum or a limit does not allow it.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="deltaPages"/> is negative.</exception>
    public long Grow(long deltaPages)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(deltaPages);
        if (Shared is not null)
        {
            long before = Shared.Grow(deltaPages, Store.Account);
            if (before >= 0)
            {
                Seen = (ulong)Shared.Length;
                Grown?.Invoke(this);
            }

            return before;
        }

        long pages = PageCount;
        if (deltaPages > (long)Math.Min(_maximum ?? MaxPages, MaxPages) - pages)
        {
            return -1;
        }

        if (deltaPages != 0)
        {
            long bytes = (pages + deltaPages) * PageSize;
            if (!_charge!.TryResize(bytes))
            {
                return -1;
            }

            try
            {
                var grown = new byte[bytes];
                Bytes.CopyTo(grown, 0);
                Bytes = grown;
                Seen = (ulong)bytes;
            }
            catch (OutOfMemoryException)
            {
                _charge!.TryResize(Bytes.Length);
                return -1;
            }
        }

        Grown?.Invoke(this);
        return pages;
    }
}

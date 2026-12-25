namespace RecursiveAI.OneWasm;

/// <summary>A linear memory. Its bytes are little-endian.</summary>
public sealed class WasmMemory : WasmExtern
{
    /// <summary>Bytes in a page.</summary>
    public const int PageSize = 65536;

    // The most pages an array can hold.
    internal const int MaxPages = 32767;

    private readonly ulong? _maximum;
    private readonly Runtime.Charge _charge;
    internal byte[] Bytes;

    internal WasmMemory(WasmStore store, byte[] buffer, ulong? maximum, Runtime.Charge charge)
        : base(store)
    {
        Bytes = buffer;
        _maximum = maximum;
        _charge = charge;
    }

    /// <summary>
    /// Raised after the memory grew, when <see cref="Buffer"/> is already the new array (also for a growth by
    /// zero pages, after which the array may be the same).
    /// </summary>
    public event Action<WasmMemory>? Grown;

    /// <inheritdoc/>
    public override WasmExternType Type => new WasmMemoryType((ulong)PageCount, _maximum);

    /// <summary>The size in pages.</summary>
    public long PageCount => Buffer.Length / PageSize;

    /// <summary>
    /// The bytes themselves, not a copy; its length is the memory's size. Growing replaces the array, so do not
    /// keep it across a call into WebAssembly or out to a host function.
    /// </summary>
    public byte[] Buffer => Bytes;

    /// <summary>
    /// Adds zeroed pages. Just under 2 GiB is the most a memory can hold, whatever maximum it declares.
    /// </summary>
    /// <returns>The size in pages before, or -1 when the maximum or a limit does not allow it.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="deltaPages"/> is negative.</exception>
    public long Grow(long deltaPages)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(deltaPages);
        long pages = PageCount;
        if (deltaPages > (long)Math.Min(_maximum ?? MaxPages, MaxPages) - pages)
        {
            return -1;
        }

        if (deltaPages != 0)
        {
            long bytes = (pages + deltaPages) * PageSize;
            if (!_charge.TryResize(bytes))
            {
                return -1;
            }

            try
            {
                _charge.Replacing(Bytes.Length, bytes);
                var grown = new byte[bytes];
                Bytes.CopyTo(grown, 0);
                Bytes = grown;
            }
            catch (OutOfMemoryException)
            {
                _charge.TryResize(Bytes.Length);
                return -1;
            }
        }

        Grown?.Invoke(this);
        return pages;
    }
}

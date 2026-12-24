namespace RecursiveAI.OneWasm;

/// <summary>A linear memory. Its bytes are little-endian.</summary>
public sealed class WasmMemory : WasmExtern
{
    /// <summary>Bytes in a page.</summary>
    public const int PageSize = 65536;

    internal WasmMemory(WasmStore store)
        : base(store)
    {
    }

    /// <summary>
    /// Raised after the memory grew, when <see cref="Buffer"/> is already the new array (also for a growth by
    /// zero pages, after which the array may be the same).
    /// </summary>
    public event Action<WasmMemory>? Grown;

    /// <inheritdoc/>
    public override WasmExternType Type => throw new NotImplementedException();

    /// <summary>The size in pages.</summary>
    public long PageCount => Buffer.Length / PageSize;

    /// <summary>
    /// The bytes themselves, not a copy; its length is the memory's size. Growing replaces the array, so do not
    /// keep it across a call into WebAssembly or out to a host function.
    /// </summary>
    public byte[] Buffer => throw new NotImplementedException();

    /// <summary>
    /// Adds zeroed pages. Just under 2 GiB is the most a memory can hold, whatever maximum it declares.
    /// </summary>
    /// <returns>The size in pages before, or -1 when the maximum or a limit does not allow it.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="deltaPages"/> is negative.</exception>
    public long Grow(long deltaPages)
    {
        Grown?.Invoke(this);
        throw new NotImplementedException();
    }
}

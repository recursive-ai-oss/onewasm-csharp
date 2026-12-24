namespace RecursiveAI.OneWasm;

/// <summary>A table of references.</summary>
public sealed class WasmTable : WasmExtern
{
    internal WasmTable(WasmStore store)
        : base(store)
    {
    }

    /// <inheritdoc/>
    public override WasmExternType Type => throw new NotImplementedException();

    /// <summary>The number of elements.</summary>
    public long Length => throw new NotImplementedException();

    /// <summary>Reads an element.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The index is out of bounds.</exception>
    public WasmValue Get(long index) => throw new NotImplementedException();

    /// <summary>Writes an element.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The index is out of bounds.</exception>
    /// <exception cref="ArgumentException">The value's type or store does not match.</exception>
    public void Set(long index, WasmValue value) => throw new NotImplementedException();

    /// <summary>Adds elements set to <paramref name="initial"/>.</summary>
    /// <returns>The number of elements before, or -1 when the maximum or a limit does not allow it.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="delta"/> is negative.</exception>
    /// <exception cref="ArgumentException">The value's type or store does not match.</exception>
    public long Grow(long delta, WasmValue initial) => throw new NotImplementedException();
}

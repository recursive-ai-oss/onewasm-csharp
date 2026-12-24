namespace RecursiveAI.OneWasm;

/// <summary>A table of references.</summary>
public sealed class WasmTable : WasmExtern
{
    private readonly WasmTableType _type;
    private readonly Runtime.Charge _charge;
    private object?[] _elements;
    private int _count;

    internal WasmTable(WasmStore store, WasmTableType type, int count, Runtime.Charge charge)
        : base(store)
    {
        _type = type;
        _charge = charge;
        _count = count;
        _elements = new object?[count];
    }

    internal WasmValueType ElementType => _type.ElementType;

    /// <summary>The elements themselves. Growing replaces the array.</summary>
    internal Span<object?> Elements => _elements.AsSpan(0, _count);

    /// <inheritdoc/>
    public override WasmExternType Type => new WasmTableType(ElementType, (ulong)_count, _type.Maximum);

    /// <summary>The number of elements.</summary>
    public long Length => _count;

    /// <summary>Reads an element.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The index is out of bounds.</exception>
    public WasmValue Get(long index)
    {
        CheckIndex(index);
        return WasmValue.FromRaw(ElementType, 0, 0, _elements[index]);
    }

    /// <summary>Writes an element.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The index is out of bounds.</exception>
    /// <exception cref="ArgumentException">The value's type or store does not match.</exception>
    public void Set(long index, WasmValue value)
    {
        CheckIndex(index);
        Store.CheckValue(value, ElementType, nameof(value));
        _elements[index] = value.Reference;
    }

    /// <summary>Adds elements set to <paramref name="initial"/>.</summary>
    /// <returns>The number of elements before, or -1 when the maximum or a limit does not allow it.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="delta"/> is negative.</exception>
    /// <exception cref="ArgumentException">The value's type or store does not match.</exception>
    public long Grow(long delta, WasmValue initial)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(delta);
        Store.CheckValue(initial, ElementType, nameof(initial));
        return GrowElements(delta, initial.Reference);
    }

    internal long GrowElements(long delta, object? initial)
    {
        int old = _count;
        long limit = Math.Min(Store.Limits.MaxTableElements, Array.MaxLength);
        if (_type.Maximum is { } maximum && maximum < (ulong)limit)
        {
            limit = (long)maximum;
        }

        if (delta > limit - old)
        {
            return -1;
        }

        int count = old + (int)delta;
        if (count > _elements.Length)
        {
            // Room to spare, so that growing one element at a time does not copy each time.
            int capacity = (int)Math.Max(count, Math.Min(limit, _elements.Length * 2L));
            if (!_charge.TryResize(capacity * 8L))
            {
                return -1;
            }

            try
            {
                Array.Resize(ref _elements, capacity);
            }
            catch (OutOfMemoryException)
            {
                _charge.TryResize(_elements.Length * 8L);
                return -1;
            }
        }

        _elements.AsSpan(old, (int)delta).Fill(initial);
        _count = count;
        return old;
    }

    private void CheckIndex(long index)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, _count);
    }
}

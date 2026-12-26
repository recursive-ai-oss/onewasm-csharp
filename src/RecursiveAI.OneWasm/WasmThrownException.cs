using RecursiveAI.OneWasm.Runtime;

namespace RecursiveAI.OneWasm;

/// <summary>
/// A WebAssembly exception: a tag and its values. It reaches the host when no WebAssembly handler catches it, and
/// a host function throws one of its own store to raise it in the code that called; another store's passes through. An <c>exnref</c> refers to this object, so it
/// keeps its identity however often it is thrown again. Only these are caught by <c>catch_all</c>: traps, limits
/// and other .NET exceptions pass through every handler.
/// </summary>
#pragma warning disable CA1032 // An exception without a tag would mean nothing.
public sealed class WasmThrownException : WasmException
#pragma warning restore CA1032
{
    private readonly WasmValue[] _values;
    private Charge? _charge;
    private bool _metered;

    /// <summary>Makes an exception to throw from a host function.</summary>
    /// <param name="tag">What it is.</param>
    /// <param name="values">What it carries, matching the tag's type.</param>
    /// <exception cref="ArgumentException">The values do not match the tag or belong to another store.</exception>
    /// <exception cref="WasmLimitException">The tag's store has no memory left to charge it to.</exception>
    public WasmThrownException(WasmTag tag, params ReadOnlySpan<WasmValue> values)
        : this(Checked(tag, values), values.ToArray()) => Keep(tag.Store);

    internal WasmThrownException(WasmTag tag, WasmValue[] values)
        : base("A WebAssembly exception was not caught.")
    {
        Tag = tag;
        _values = values;
    }

    /// <summary>What it is.</summary>
    public WasmTag Tag { get; }

    /// <summary>What it carries.</summary>
    public IReadOnlyList<WasmValue> Values => Array.AsReadOnly(_values);

    internal ReadOnlySpan<WasmValue> ValueSpan => _values;

    // Charged to the store once, when it is first made an object, and given back when it is collected. Where that
    // happens depends on how the code runs (compiled code makes one to get out of its frames), so a meter is not
    // told here but by Keep.
    internal void Retain(WasmStore store)
    {
        if (_charge is null)
        {
            var charge = new Charge(store.Account);
            charge.Grow(Size, metered: false);
            _charge = charge;
        }
    }

    // For an exception the program or the host holds on to: made by the host, kept by a handler or leaving to the
    // host. A meter hears of it once, at the same point however the code runs.
    internal void Keep(WasmStore store)
    {
        Retain(store);
        if (!_metered)
        {
            store.Account.Meter?.Invoke(Size);
            _metered = true;
        }
    }

    // The object, its values and the .NET stack trace a thrown one carries. The trace does not grow as the exception
    // crosses calls between the host and WebAssembly, since each throw starts it anew, and the store drops the long
    // one that compiled frames leave (see DropTrace).
    private long Size => 2240 + (_values.Length * 40L);

    private static WasmTag Checked(WasmTag tag, ReadOnlySpan<WasmValue> values)
    {
        ArgumentNullException.ThrowIfNull(tag);
        var types = tag.TagType.Parameters;
        if (values.Length != types.Length)
        {
            throw new ArgumentException($"The tag takes {types.Length} values.", nameof(values));
        }

        for (int i = 0; i < values.Length; i++)
        {
            tag.Store.CheckValue(values[i], types[i], nameof(values));
        }

        return tag;
    }
}

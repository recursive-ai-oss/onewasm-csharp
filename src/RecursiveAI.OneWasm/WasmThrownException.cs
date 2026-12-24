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

    /// <summary>Makes an exception to throw from a host function.</summary>
    /// <param name="tag">What it is.</param>
    /// <param name="values">What it carries, matching the tag's type.</param>
    /// <exception cref="ArgumentException">The values do not match the tag or belong to another store.</exception>
    /// <exception cref="WasmLimitException">The tag's store has no memory left to charge it to.</exception>
    public WasmThrownException(WasmTag tag, params ReadOnlySpan<WasmValue> values)
        : this(Checked(tag, values), values.ToArray()) => Retain(tag.Store);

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

    // Charged once, when it is made for a host or by a handler that keeps it, and given back when it is collected.
    internal void Retain(WasmStore store)
    {
        if (_charge is null)
        {
            var charge = new Charge(store.Account);

            // A thrown object also carries a .NET stack trace, which gets longer with each call from the host
            // that it may have to cross.
            charge.Grow(192 + (_values.Length * 40L) + (2048L * store.HostNesting));
            _charge = charge;
        }
    }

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

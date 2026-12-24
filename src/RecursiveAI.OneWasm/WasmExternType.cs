using System.Collections.Immutable;
using RecursiveAI.OneWasm.Types;

namespace RecursiveAI.OneWasm;

/// <summary>The kinds of thing a module imports and exports.</summary>
public enum WasmExternalKind
{
    /// <summary>A function.</summary>
    Function,

    /// <summary>A table of references.</summary>
    Table,

    /// <summary>A linear memory.</summary>
    Memory,

    /// <summary>A global variable.</summary>
    Global,

    /// <summary>A tag, which names a kind of exception.</summary>
    Tag,
}

/// <summary>The type of an import or export.</summary>
public abstract record WasmExternType
{
    private protected WasmExternType()
    {
    }

    /// <summary>Which kind of thing this describes.</summary>
    public abstract WasmExternalKind Kind { get; }
}

/// <summary>A function's parameter and result types. Two are equal when both lists are.</summary>
public sealed record WasmFunctionType : WasmExternType
{
    /// <summary>Makes a function type.</summary>
    public WasmFunctionType(ReadOnlySpan<WasmValueType> parameters, ReadOnlySpan<WasmValueType> results)
    {
        Parameters = [.. parameters];
        Results = [.. results];
    }

    /// <summary>The parameter types, in order.</summary>
    public ImmutableArray<WasmValueType> Parameters { get; }

    /// <summary>The result types, in order.</summary>
    public ImmutableArray<WasmValueType> Results { get; }

    /// <summary>The module type this signature is of, or null for one the host made.</summary>
    internal TypeDefinition? Definition { get; init; }

    /// <inheritdoc/>
    public override WasmExternalKind Kind => WasmExternalKind.Function;

    /// <inheritdoc/>
    public bool Equals(WasmFunctionType? other) =>
        other is not null && Parameters.AsSpan().SequenceEqual(other.Parameters.AsSpan())
        && Results.AsSpan().SequenceEqual(other.Results.AsSpan());

    /// <inheritdoc/>
    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Parameters.Length);
        foreach (WasmValueType type in Parameters)
        {
            hash.Add(type);
        }

        foreach (WasmValueType type in Results)
        {
            hash.Add(type);
        }

        return hash.ToHashCode();
    }
}

/// <summary>A table's element type and size limits, in elements.</summary>
/// <param name="ElementType">A reference type.</param>
/// <param name="Minimum">The initial number of elements.</param>
/// <param name="Maximum">The declared maximum, or null for none.</param>
public sealed record WasmTableType(WasmValueType ElementType, ulong Minimum, ulong? Maximum = null) : WasmExternType
{
    /// <summary>Whether the table is indexed with <c>i64</c> rather than <c>i32</c>. Default false.</summary>
    public bool Is64 { get; init; }

    /// <inheritdoc/>
    public override WasmExternalKind Kind => WasmExternalKind.Table;
}

/// <summary>
/// A memory's size limits, in pages of <see cref="WasmMemory.PageSize"/> bytes. Either may be as large as the
/// specification allows: 65,536 pages, or 2^48 for a memory with 64-bit addresses. A declared maximum above what
/// the engine can hold (just under 2 GiB) is accepted; only growth that reaches past the engine's ceiling is
/// refused.
/// </summary>
/// <param name="Minimum">The initial number of pages.</param>
/// <param name="Maximum">The declared maximum, or null for none.</param>
public sealed record WasmMemoryType(ulong Minimum, ulong? Maximum = null) : WasmExternType
{
    /// <summary>Whether the memory's addresses are <c>i64</c> rather than <c>i32</c>. Default false.</summary>
    public bool Is64 { get; init; }

    /// <summary>
    /// Whether several threads can use the memory (threads proposal); such a type has a maximum. Default false.
    /// </summary>
    public bool Shared { get; init; }

    /// <inheritdoc/>
    public override WasmExternalKind Kind => WasmExternalKind.Memory;
}

/// <summary>A global's value type and whether it can be assigned.</summary>
/// <param name="ValueType">The type of the value held.</param>
/// <param name="Mutable">Whether the value can change.</param>
public sealed record WasmGlobalType(WasmValueType ValueType, bool Mutable) : WasmExternType
{
    /// <inheritdoc/>
    public override WasmExternalKind Kind => WasmExternalKind.Global;
}

/// <summary>The values an exception of a tag carries. Two are equal when the lists are.</summary>
public sealed record WasmTagType : WasmExternType
{
    /// <summary>Makes a tag type.</summary>
    public WasmTagType(params ReadOnlySpan<WasmValueType> parameters) => Parameters = [.. parameters];

    /// <summary>The types of the values, in order.</summary>
    public ImmutableArray<WasmValueType> Parameters { get; }

    /// <summary>The module type it was declared with, or null for one the host made.</summary>
    internal TypeDefinition? Definition { get; init; }

    // Its defined type, which imports must match exactly.
    internal TypeDefinition Defined => Definition ?? TypeDefinition.Of(new WasmFunctionType(Parameters.AsSpan(), []));

    /// <inheritdoc/>
    public override WasmExternalKind Kind => WasmExternalKind.Tag;

    /// <inheritdoc/>
    public bool Equals(WasmTagType? other) => other is not null && Parameters.AsSpan().SequenceEqual(other.Parameters.AsSpan());

    /// <inheritdoc/>
    public override int GetHashCode()
    {
        var hash = new HashCode();
        foreach (WasmValueType type in Parameters)
        {
            hash.Add(type);
        }

        return hash.ToHashCode();
    }
}

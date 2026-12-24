using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using RecursiveAI.OneWasm.Types;

namespace RecursiveAI.OneWasm.Runtime;

/// <summary>A defined type in one store: what its structures and arrays carry.</summary>
internal sealed class RuntimeType(WasmStore store, TypeDefinition definition)
{
    public WasmStore Store { get; } = store;

    public TypeDefinition Definition { get; } = definition;
}

/// <summary>A structure or array, collected by .NET.</summary>
internal abstract class WasmObject(RuntimeType type)
{
    public readonly RuntimeType Type = type;
}

/// <summary>A structure: numbers packed into words and references apart, as <see cref="StructLayout"/> says.</summary>
internal abstract class WasmStruct(RuntimeType type) : WasmObject(type)
{
    public abstract Span<ulong> Words { get; }

    public abstract Span<object?> References { get; }

    /// <summary>About the bytes one takes, counted before it is made.</summary>
    public static long Bytes(StructLayout layout) => 32 + (8L * (layout.Words + layout.References))
        + (layout.Words > 4 ? 24 : 0) + (layout.References > 4 ? 24 : 0);

    /// <summary>A structure of zeros and nulls.</summary>
    public static WasmStruct Create(RuntimeType type, StructLayout layout) => layout.Words switch
    {
        0 => Create<None<ulong>>(type, layout),
        1 => Create<One<ulong>>(type, layout),
        2 => Create<Two<ulong>>(type, layout),
        <= 4 => Create<Four<ulong>>(type, layout),
        _ => Create<Many<ulong>>(type, layout),
    };

    private static WasmStruct Create<TWords>(RuntimeType type, StructLayout layout)
        where TWords : struct, ISlots<TWords, ulong> => layout.References switch
        {
            0 => new Shaped<TWords, None<object?>>(type, layout),
            1 => new Shaped<TWords, One<object?>>(type, layout),
            2 => new Shaped<TWords, Two<object?>>(type, layout),
            <= 4 => new Shaped<TWords, Four<object?>>(type, layout),
            _ => new Shaped<TWords, Many<object?>>(type, layout),
        };

    private sealed class Shaped<TWords, TReferences> : WasmStruct
        where TWords : struct, ISlots<TWords, ulong>
        where TReferences : struct, ISlots<TReferences, object?>
    {
        private TWords _words;
        private TReferences _references;

        public Shaped(RuntimeType type, StructLayout layout)
            : base(type)
        {
            TWords.Allocate(ref _words, layout.Words);
            TReferences.Allocate(ref _references, layout.References);
        }

        public override Span<ulong> Words => TWords.Span(ref _words);

        public override Span<object?> References => TReferences.Span(ref _references);
    }
}

/// <summary>A few slots held inside an object, so that a small structure is one allocation.</summary>
internal interface ISlots<TSelf, T>
    where TSelf : struct, ISlots<TSelf, T>
{
    static abstract Span<T> Span(ref TSelf slots);

    static virtual void Allocate(ref TSelf slots, int count)
    {
    }
}

internal struct None<T> : ISlots<None<T>, T>
{
    public static Span<T> Span(ref None<T> slots) => default;
}

internal struct One<T> : ISlots<One<T>, T>
{
    private T _value;

    public static Span<T> Span(ref One<T> slots) => new(ref slots._value);
}

internal struct Two<T> : ISlots<Two<T>, T>
{
    private Inline _values;

    public static Span<T> Span(ref Two<T> slots) => slots._values;

    [InlineArray(2)]
    private struct Inline
    {
        private T _first;
    }
}

internal struct Four<T> : ISlots<Four<T>, T>
{
    private Inline _values;

    public static Span<T> Span(ref Four<T> slots) => slots._values;

    [InlineArray(4)]
    private struct Inline
    {
        private T _first;
    }
}

internal struct Many<T> : ISlots<Many<T>, T>
{
    private T[] _values;

    public static Span<T> Span(ref Many<T> slots) => slots._values;

    public static void Allocate(ref Many<T> slots, int count) => slots._values = new T[count];
}

/// <summary>An array.</summary>
internal abstract class WasmArray(RuntimeType type) : WasmObject(type)
{
    public abstract int Length { get; }

    public static long Bytes(long length, int size) => 64 + (length * (size == 0 ? 8 : size));
}

/// <summary>An array of numbers or vectors, as little-endian bytes.</summary>
internal sealed class NumberArray(RuntimeType type, int size, int length) : WasmArray(type)
{
    public readonly byte[] Data = new byte[(long)length * size];

    /// <summary>The bytes of one element: 1, 2, 4, 8 or 16.</summary>
    public readonly int Size = size;

    public override int Length { get; } = length;

    /// <summary>Puts an element into a number slot, or two for a vector.</summary>
    public void Get(int index, Span<ulong> slot, bool signed)
    {
        ReadOnlySpan<byte> at = Data.AsSpan(index * Size, Size);
        switch (Size)
        {
            case 1:
                slot[0] = signed ? (uint)(sbyte)at[0] : at[0];
                break;
            case 2:
                ushort two = BinaryPrimitives.ReadUInt16LittleEndian(at);
                slot[0] = signed ? (uint)(short)two : two;
                break;
            case 4:
                slot[0] = BinaryPrimitives.ReadUInt32LittleEndian(at);
                break;
            case 8:
                slot[0] = BinaryPrimitives.ReadUInt64LittleEndian(at);
                break;
            default:
                slot[0] = BinaryPrimitives.ReadUInt64LittleEndian(at);
                slot[1] = BinaryPrimitives.ReadUInt64LittleEndian(at[8..]);
                break;
        }
    }

    public void Set(int index, ReadOnlySpan<ulong> slot)
    {
        Span<byte> at = Data.AsSpan(index * Size, Size);
        switch (Size)
        {
            case 1:
                at[0] = (byte)slot[0];
                break;
            case 2:
                BinaryPrimitives.WriteUInt16LittleEndian(at, (ushort)slot[0]);
                break;
            case 4:
                BinaryPrimitives.WriteUInt32LittleEndian(at, (uint)slot[0]);
                break;
            case 8:
                BinaryPrimitives.WriteUInt64LittleEndian(at, slot[0]);
                break;
            default:
                BinaryPrimitives.WriteUInt64LittleEndian(at, slot[0]);
                BinaryPrimitives.WriteUInt64LittleEndian(at[8..], slot[1]);
                break;
        }
    }
}

/// <summary>An array of references.</summary>
internal sealed class ReferenceArray(RuntimeType type, int length) : WasmArray(type)
{
    public readonly object?[] Items = new object?[length];

    public override int Length => Items.Length;
}

/// <summary>An <c>i31ref</c>: compared by value, so two objects of one value are the same reference.</summary>
internal sealed class I31(int value)
{
    private const int Lowest = -256;

    private static readonly I31[] Small = [.. Enumerable.Range(Lowest, 1280).Select(i => new I31(i))];

    /// <summary>The bytes one that is not shared takes.</summary>
    public const int Bytes = 24;

    /// <summary>The 31 bits, sign-extended.</summary>
    public readonly int Value = value;

    public static I31? Shared(int value) => (uint)(value - Lowest) < (uint)Small.Length ? Small[value - Lowest] : null;
}

internal static class Casts
{
    /// <summary>
    /// Whether a reference of the hierarchy that <paramref name="code"/> or <paramref name="definition"/> belongs
    /// to has that heap type.
    /// </summary>
    public static bool Is(object? value, byte code, TypeDefinition? definition, bool nullable)
    {
        if (value is null)
        {
            return nullable;
        }

        if (definition is not null)
        {
            TypeDefinition? actual = value is WasmFunction function ? function.DefinedType
                : (value as WasmObject)?.Type.Definition;
            return actual is not null && actual.IsSubtypeOf(definition);
        }

        return code switch
        {
            0x6D => value is I31 or WasmObject,
            0x6C => value is I31,
            0x6B => value is WasmStruct,
            0x6A => value is WasmArray,
            0x70 => value is WasmFunction,
            0x69 => value is WasmThrownException,
            0x6E or 0x6F => true,
            _ => false,
        };
    }

    public static bool Is(object? value, WasmValueType type) =>
        Is(value, type.Code, type.Definition, type.IsNullable);

    /// <summary>The <c>ref.eq</c> comparison.</summary>
    public static bool Same(object? left, object? right) =>
        ReferenceEquals(left, right) || (left is I31 a && right is I31 b && a.Value == b.Value);
}

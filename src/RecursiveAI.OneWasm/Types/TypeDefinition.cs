using System.Text;
using RecursiveAI.OneWasm.Text;
using RecursiveAI.OneWasm.Validation;

namespace RecursiveAI.OneWasm.Types;

internal enum CompositeKind : byte
{
    Function,
    Struct,
    Array,
}

/// <summary>
/// A field of a structure, or the element of an array. <paramref name="Type"/> is the type on the stack;
/// <paramref name="Size"/> is the bytes it is stored in (1 and 2 are the packed i8 and i16), or 0 for a
/// reference.
/// </summary>
internal readonly record struct FieldType(WasmValueType Type, int Size, bool Mutable);

/// <summary>
/// Where a structure keeps its fields. Numbers are packed into 64-bit words by their size, references are
/// counted apart; both in declaration order, so that a subtype's layout starts with its supertype's.
/// <paramref name="Offsets"/> holds a byte offset for a number and an index for a reference.
/// </summary>
internal sealed record StructLayout(int[] Offsets, int Words, int References, int Slots);

/// <summary>
/// A defined type. There is one object for all equal definitions in the process, whatever modules they come
/// from (iso-recursive equivalence, specification section "Recursive Types"), so types compare by reference.
/// </summary>
internal sealed class TypeDefinition
{
    private static int _lastId;

    private TypeDefinition[]? _display;
    private StructLayout? _layout;
    private TypeForm? _nullable;
    private TypeForm? _nonNull;

    private TypeDefinition()
    {
    }

    /// <summary>A number no other definition has had.</summary>
    public int Id { get; } = Interlocked.Increment(ref _lastId);

    // Keeps the whole recursion group alive with any member, so that it is found again.
    public TypeDefinition[] Group { get; private set; } = [];

    public CompositeKind Kind { get; private set; }

    public bool Final { get; private set; }

    public TypeDefinition? Super { get; private set; }

    /// <summary>The number of supertypes above it.</summary>
    public int Depth { get; private set; }

    /// <summary>For a function type, its signature.</summary>
    public WasmFunctionType? Function { get; private set; }

    /// <summary>A structure's fields, or an array's one element type.</summary>
    public FieldType[] Fields { get; private set; } = [];

    /// <summary>The one form of a reference to this type with that nullability.</summary>
    public TypeForm Form(bool nonNull)
    {
        ref TypeForm? form = ref nonNull ? ref _nonNull : ref _nullable;
        return form ?? Interlocked.CompareExchange(ref form, MakeForm(nonNull), null) ?? form!;
    }

    private TypeForm MakeForm(bool nonNull)
    {
        byte code = Kind switch
        {
            CompositeKind.Function => 0x70,
            CompositeKind.Struct => 0x6B,
            _ => 0x6A,
        };
        return new TypeForm(code, nonNull, this);
    }

    /// <summary>For a structure, whether every field has a default value.</summary>
    public bool IsDefaultable { get; private set; }

    public StructLayout Layout => _layout ?? Volatile.Read(ref _layout) ?? MakeLayout();

    /// <summary>Constant time: each type knows its chain of supertypes by depth, built when first asked for.</summary>
    public bool IsSubtypeOf(TypeDefinition other) =>
        ReferenceEquals(this, other) || (Depth > other.Depth && ReferenceEquals((_display ?? MakeDisplay())[other.Depth], other));

    private TypeDefinition[] MakeDisplay()
    {
        var display = new TypeDefinition[Depth + 1];
        for (TypeDefinition? type = this; type is not null; type = type.Super)
        {
            display[type.Depth] = type;
        }

        Volatile.Write(ref _display, display);
        return display;
    }

    private StructLayout MakeLayout()
    {
        var offsets = new int[Fields.Length];
        int bytes = 0;
        int references = 0;
        int slots = 0;
        for (int i = 0; i < Fields.Length; i++)
        {
            int size = Fields[i].Size;
            slots += Runtime.FrameLayout.Width(Fields[i].Type);
            if (size == 0)
            {
                offsets[i] = references++;
            }
            else
            {
                bytes = (bytes + size - 1) & -size;
                offsets[i] = bytes;
                bytes += size;
            }
        }

        var layout = new StructLayout(offsets, (bytes + 7) / 8, references, slots);
        Volatile.Write(ref _layout, layout);
        return layout;
    }

    // ---- Interning -------------------------------------------------------------------------------------

    private static readonly Lock Gate = new();

    // By the group's structure. Weak, so that the types of modules nobody holds go away.
    private static readonly Dictionary<string, WeakReference<TypeDefinition[]>> Groups = new(StringComparer.Ordinal);
    private static int _sweepAt = 64;

    /// <summary>
    /// The definitions of one recursion group: the existing ones if an equal group is known. Type references
    /// inside it are indexes from <paramref name="first"/> up; those below name <paramref name="earlier"/>.
    /// </summary>
    /// <remarks>A group can be most of a module, so <paramref name="walker"/> counts it and can stop it.</remarks>
    /// <exception cref="WasmCompileException">A declared supertype does not allow the type.</exception>
    /// <exception cref="WasmLimitException">A chain of supertypes is too deep.</exception>
    public static TypeDefinition[] Intern(RawType[] group, int first, ReadOnlySpan<TypeDefinition> earlier, int offset, CodeWalker? walker = null)
    {
        string key = Key(group, first, earlier, walker);
        lock (Gate)
        {
            if (Find(key) is { } known)
            {
                return known;
            }
        }

        // Made outside the lock, so that a module with large types does not hold up every other compile.
        TypeDefinition[] made = Make(group, first, earlier, offset, walker);
        lock (Gate)
        {
            if (Find(key) is { } raced)
            {
                return raced;
            }

            if (Groups.Count >= _sweepAt)
            {
                foreach ((string name, WeakReference<TypeDefinition[]> entry) in Groups)
                {
                    if (!entry.TryGetTarget(out _))
                    {
                        Groups.Remove(name);
                    }
                }

                _sweepAt = Math.Max(64, Groups.Count * 2);
            }

            Groups[key] = new WeakReference<TypeDefinition[]>(made);
            return made;
        }
    }

    private static TypeDefinition[]? Find(string key) =>
        Groups.TryGetValue(key, out WeakReference<TypeDefinition[]>? known) && known.TryGetTarget(out TypeDefinition[]? found)
            ? found
            : null;

    /// <summary>The type of a function type made by the host: final, without supertype, in a group of its own.</summary>
    public static TypeDefinition Of(WasmFunctionType type)
    {
        static RawValue[] Raw(ReadOnlySpan<WasmValueType> types)
        {
            var raw = new RawValue[types.Length];
            for (int i = 0; i < types.Length; i++)
            {
                raw[i] = new RawValue(types[i], -1);
            }

            return raw;
        }

        var only = new RawType(CompositeKind.Function, true, -1, Raw(type.Parameters.AsSpan()), Raw(type.Results.AsSpan()), []);
        return Intern([only], 0, [], 0)[0];
    }

    /// <summary>What a type counts for, by the values it names.</summary>
    public static long Steps(in RawType type) =>
        CodeWalker.ItemSteps + (8L * (type.Parameters.Length + type.Results.Length + type.Fields.Length));

    private static string Key(RawType[] group, int first, ReadOnlySpan<TypeDefinition> earlier, CodeWalker? walker)
    {
        var key = new ByteWriter();

        void Value(in RawValue value, ReadOnlySpan<TypeDefinition> earlier)
        {
            key.Byte(value.Type.Code);
            key.Byte((value.Type.IsNullable ? 1 : 0) | (value.Size << 1));
            key.Byte(value.Mutable ? 1 : 0);
            TypeDefinition? outside = value.Index < 0 ? value.Type.Definition
                : value.Index < first ? earlier[value.Index] : null;
            if (outside is not null)
            {
                key.Byte(1);
                key.Unsigned((uint)outside.Id);
            }
            else if (value.Index >= 0)
            {
                key.Byte(2);
                key.Unsigned((uint)(value.Index - first));
            }
            else
            {
                key.Byte(0);
            }
        }

        key.Unsigned((uint)group.Length);
        foreach (RawType type in group)
        {
            walker?.Count(Steps(type));
            key.Byte((int)type.Kind);
            key.Byte(type.Final ? 1 : 0);
            if (type.Super < 0)
            {
                key.Byte(0);
            }
            else if (type.Super < first)
            {
                key.Byte(1);
                key.Unsigned((uint)earlier[type.Super].Id);
            }
            else
            {
                key.Byte(2);
                key.Unsigned((uint)(type.Super - first));
            }

            foreach (RawValue[] list in (ReadOnlySpan<RawValue[]>)[type.Parameters, type.Results, type.Fields])
            {
                key.Unsigned((uint)list.Length);
                foreach (RawValue value in list)
                {
                    Value(value, earlier);
                }
            }
        }

        return Encoding.Latin1.GetString(key.Span);
    }

    private static TypeDefinition[] Make(
        RawType[] group, int first, ReadOnlySpan<TypeDefinition> earlier, int offset, CodeWalker? walker)
    {
        var made = new TypeDefinition[group.Length];
        for (int i = 0; i < made.Length; i++)
        {
            made[i] = new TypeDefinition { Kind = group[i].Kind, Final = group[i].Final, Group = made };
        }

        // Supertypes come before their subtypes, so each depth is known when it is needed.
        for (int i = 0; i < made.Length; i++)
        {
            int index = group[i].Super;
            if (index < 0)
            {
                continue;
            }

            if (index >= first + i)
            {
                throw Binary.Reader.Error("unknown type: a supertype must come first", offset);
            }

            TypeDefinition super = index < first ? earlier[index] : made[index - first];
            made[i].Super = super;
            made[i].Depth = super.Depth + 1;
            if (made[i].Depth > WasmLimits.MaxSubtypingDepth)
            {
                throw new WasmLimitException(
                    WasmLimitKind.Types, $"A type has more than {WasmLimits.MaxSubtypingDepth} supertypes.");
            }
        }

        for (int i = 0; i < made.Length; i++)
        {
            RawType raw = group[i];
            walker?.Count(Steps(raw));
            WasmValueType[] parameters = Resolve(raw.Parameters, made, first, earlier);
            WasmValueType[] results = Resolve(raw.Results, made, first, earlier);
            WasmValueType[] types = Resolve(raw.Fields, made, first, earlier);
            if (raw.Kind == CompositeKind.Function)
            {
                made[i].Function = new WasmFunctionType(parameters, results) { Definition = made[i] };
            }
            else
            {
                var fields = new FieldType[types.Length];
                for (int f = 0; f < fields.Length; f++)
                {
                    fields[f] = new FieldType(types[f], raw.Fields[f].Size, raw.Fields[f].Mutable);
                }

                made[i].Fields = fields;
                made[i].IsDefaultable = Array.TrueForAll(fields, static f => f.Type.IsDefaultable);
            }
        }

        foreach (TypeDefinition type in made)
        {
            if (type.Super is { } super && !Fits(type, super))
            {
                throw Binary.Reader.Error("sub type does not match its supertype", offset);
            }
        }

        return made;
    }

    private static WasmValueType[] Resolve(RawValue[] values, TypeDefinition[] made, int first, ReadOnlySpan<TypeDefinition> earlier)
    {
        var types = new WasmValueType[values.Length];
        for (int i = 0; i < values.Length; i++)
        {
            (WasmValueType type, int index) = (values[i].Type, values[i].Index);
            types[i] = index < 0 ? type
                : new WasmValueType(index < first ? earlier[index] : made[index - first], !type.IsNullable);
        }

        return types;
    }

    // Whether a type may declare that supertype (specification section "Composite Types", matching).
    private static bool Fits(TypeDefinition type, TypeDefinition super)
    {
        if (super.Final || type.Kind != super.Kind)
        {
            return false;
        }

        if (type.Function is { } function)
        {
            WasmFunctionType wanted = super.Function!;
            if (function.Parameters.Length != wanted.Parameters.Length || function.Results.Length != wanted.Results.Length)
            {
                return false;
            }

            for (int i = 0; i < function.Parameters.Length; i++)
            {
                if (!wanted.Parameters[i].Matches(function.Parameters[i]))
                {
                    return false;
                }
            }

            for (int i = 0; i < function.Results.Length; i++)
            {
                if (!function.Results[i].Matches(wanted.Results[i]))
                {
                    return false;
                }
            }

            return true;
        }

        if (type.Fields.Length < super.Fields.Length)
        {
            return false;
        }

        for (int i = 0; i < super.Fields.Length; i++)
        {
            FieldType mine = type.Fields[i];
            FieldType theirs = super.Fields[i];
            if (mine.Mutable != theirs.Mutable || mine.Size != theirs.Size || !mine.Type.Matches(theirs.Type)
                || (mine.Mutable && mine.Type != theirs.Type))
            {
                return false;
            }
        }

        return true;
    }
}

/// <summary>
/// A value type as a type section writes it. With <paramref name="Index"/> of 0 or more, the heap type is that
/// type and <paramref name="Type"/> gives only nullability.
/// </summary>
internal readonly record struct RawValue(WasmValueType Type, int Index, int Size = 0, bool Mutable = false);

/// <summary>A type as a type section writes it; <paramref name="Super"/> is -1 without one.</summary>
internal readonly record struct RawType(
    CompositeKind Kind, bool Final, int Super, RawValue[] Parameters, RawValue[] Results, RawValue[] Fields);

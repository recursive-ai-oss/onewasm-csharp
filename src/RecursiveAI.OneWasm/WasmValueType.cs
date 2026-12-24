using RecursiveAI.OneWasm.Types;

namespace RecursiveAI.OneWasm;

/// <summary>
/// The type of a WebAssembly value (specification section "Value Types"): a number, a vector, or a reference
/// with a heap type and whether it may be null. A heap type a module defines is equal in two modules when the
/// definitions are. The <c>default</c> instance is not a type; it compares unequal to every type below.
/// </summary>
public readonly struct WasmValueType : IEquatable<WasmValueType>
{
    // The abstract heap type of a reference that validation knows nothing about, in unreachable code.
    private const byte Bottom = 0x68;

    // One object for each type, so that the struct is a single reference: validation moves these all the time,
    // and compares them by that reference. Null is the default instance.
    private readonly TypeForm? _form;

    internal WasmValueType(byte code, bool nonNull = false) => _form = TypeForm.Abstract(code, nonNull);

    internal WasmValueType(TypeDefinition definition, bool nonNull) => _form = definition.Form(nonNull);

    /// <summary>32-bit integer.</summary>
    public static WasmValueType I32 => Known.I32;

    /// <summary>64-bit integer.</summary>
    public static WasmValueType I64 => Known.I64;

    /// <summary>32-bit IEEE 754 float.</summary>
    public static WasmValueType F32 => Known.F32;

    /// <summary>64-bit IEEE 754 float.</summary>
    public static WasmValueType F64 => Known.F64;

    /// <summary>128-bit vector.</summary>
    public static WasmValueType V128 => Known.V128;

    /// <summary>Nullable reference to a function.</summary>
    public static WasmValueType FuncRef => Known.FuncRef;

    /// <summary>Nullable reference to a host object.</summary>
    public static WasmValueType ExternRef => Known.ExternRef;

    /// <summary>Nullable reference to any internal object (<c>anyref</c>).</summary>
    public static WasmValueType AnyRef => Known.AnyRef;

    /// <summary>Nullable reference that <c>ref.eq</c> can compare (<c>eqref</c>).</summary>
    public static WasmValueType EqRef => Known.EqRef;

    /// <summary>Nullable reference to a 31-bit integer (<c>i31ref</c>).</summary>
    public static WasmValueType I31Ref => Known.I31Ref;

    /// <summary>Nullable reference to any structure.</summary>
    public static WasmValueType StructRef => Known.StructRef;

    /// <summary>Nullable reference to any array.</summary>
    public static WasmValueType ArrayRef => Known.ArrayRef;

    /// <summary>Nullable reference to a WebAssembly exception.</summary>
    public static WasmValueType ExnRef => Known.ExnRef;

    /// <summary>Whether this is a reference type.</summary>
    public bool IsReference => (uint)(Code - Bottom) <= 0x74 - Bottom;

    /// <summary>Whether this is a reference type that holds null.</summary>
    public bool IsNullable => IsReference && !NonNull;

    // The byte the binary format uses for the type; for a defined heap type, the byte of func, struct or array.
    internal byte Code => _form is { } form ? form.Code : (byte)0;

    private bool NonNull => _form is { NonNull: true };

    /// <summary>The defined heap type, or null for a number or an abstract heap type.</summary>
    internal TypeDefinition? Definition => _form?.Definition;

    /// <summary>Whether a local or field of this type has a value before one is set.</summary>
    internal bool IsDefaultable => !NonNull;

    internal static WasmValueType BottomReference => new(Bottom, true);

    /// <summary>The abstract heap type at the top of a reference type's hierarchy: any, func, extern or exn.</summary>
    internal byte Top => Code switch
    {
        0x70 or 0x73 => 0x70,
        0x6F or 0x72 => 0x6F,
        0x69 or 0x74 => 0x69,
        Bottom => Bottom,
        _ => 0x6E,
    };

    internal WasmValueType AsNonNull() => Definition is { } definition ? new(definition, true) : new(Code, true);

    internal WasmValueType AsNullable() => Definition is { } definition ? new(definition, false) : new(Code, false);

    /// <summary>Whether every value of this type is one of <paramref name="other"/> (specification section "Matching").</summary>
    internal bool Matches(WasmValueType other)
    {
        if (this == other)
        {
            return true;
        }

        if (!IsReference || !other.IsReference || (!NonNull && other.NonNull))
        {
            return false;
        }

        if (Code == Bottom)
        {
            return true;
        }

        if (other.Definition is { } wanted)
        {
            return Definition is { } actual ? actual.IsSubtypeOf(wanted)
                : Code == (wanted.Kind == CompositeKind.Function ? 0x73 : 0x71);
        }

        return other.Code switch
        {
            0x6E => Top == 0x6E,
            0x6D => Code is 0x6D or 0x6C or 0x6B or 0x6A or 0x71,
            0x6C or 0x6B or 0x6A => Code == other.Code || Code == 0x71,
            0x70 => Top == 0x70,
            0x6F => Top == 0x6F,
            0x69 => Top == 0x69,
            _ => Code == other.Code,
        };
    }

    /// <summary>Whether two types are the same.</summary>
    public static bool operator ==(WasmValueType left, WasmValueType right) => ReferenceEquals(left._form, right._form);

    /// <summary>Whether two types differ.</summary>
    public static bool operator !=(WasmValueType left, WasmValueType right) => !(left == right);

    /// <inheritdoc/>
    public bool Equals(WasmValueType other) => this == other;

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is WasmValueType other && this == other;

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(Code, NonNull, Definition?.Id);

    /// <summary>
    /// The name used by the text format, or <c>none</c> for the <c>default</c> instance. A defined heap type shows
    /// only its kind, as in <c>(ref null &lt;struct type&gt;)</c>, so that messages are the same in every run.
    /// </summary>
    public override string ToString()
    {
        if (Definition is { } definition)
        {
            string kind = definition.Kind switch
            {
                CompositeKind.Function => "func",
                CompositeKind.Struct => "struct",
                _ => "array",
            };
            return $"(ref {(NonNull ? "" : "null ")}<{kind} type>)";
        }

        (string heap, string shorthand) = Code switch
        {
            0x70 => ("func", "funcref"),
            0x6F => ("extern", "externref"),
            0x6E => ("any", "anyref"),
            0x6D => ("eq", "eqref"),
            0x6C => ("i31", "i31ref"),
            0x6B => ("struct", "structref"),
            0x6A => ("array", "arrayref"),
            0x69 => ("exn", "exnref"),
            0x71 => ("none", "nullref"),
            0x72 => ("noextern", "nullexternref"),
            0x73 => ("nofunc", "nullfuncref"),
            0x74 => ("noexn", "nullexnref"),
            _ => ("", ""),
        };
        return heap.Length != 0 ? NonNull ? $"(ref {heap})" : shorthand : Code switch
        {
            0x7F => "i32",
            0x7E => "i64",
            0x7D => "f32",
            0x7C => "f64",
            0x7B => "v128",
            _ => "none",
        };
    }

    // Apart from the type, so that reading one is a constant once compiled.
    private static class Known
    {
        public static readonly WasmValueType I32 = new(0x7F);
        public static readonly WasmValueType I64 = new(0x7E);
        public static readonly WasmValueType F32 = new(0x7D);
        public static readonly WasmValueType F64 = new(0x7C);
        public static readonly WasmValueType V128 = new(0x7B);
        public static readonly WasmValueType FuncRef = new(0x70);
        public static readonly WasmValueType ExternRef = new(0x6F);
        public static readonly WasmValueType AnyRef = new(0x6E);
        public static readonly WasmValueType EqRef = new(0x6D);
        public static readonly WasmValueType I31Ref = new(0x6C);
        public static readonly WasmValueType StructRef = new(0x6B);
        public static readonly WasmValueType ArrayRef = new(0x6A);
        public static readonly WasmValueType ExnRef = new(0x69);
    }
}

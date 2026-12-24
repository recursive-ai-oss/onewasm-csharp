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

    private readonly TypeDefinition? _definition;

    // The byte the binary format uses for the type; for a defined heap type, the byte of func, struct or array.
    private readonly byte _code;

    private readonly bool _nonNull;

    internal WasmValueType(byte code, bool nonNull = false)
    {
        _code = code;
        _nonNull = nonNull;
    }

    internal WasmValueType(TypeDefinition definition, bool nonNull)
    {
        _definition = definition;
        _code = definition.Kind switch
        {
            CompositeKind.Function => 0x70,
            CompositeKind.Struct => 0x6B,
            _ => 0x6A,
        };
        _nonNull = nonNull;
    }

    /// <summary>32-bit integer.</summary>
    public static WasmValueType I32 => new(0x7F);

    /// <summary>64-bit integer.</summary>
    public static WasmValueType I64 => new(0x7E);

    /// <summary>32-bit IEEE 754 float.</summary>
    public static WasmValueType F32 => new(0x7D);

    /// <summary>64-bit IEEE 754 float.</summary>
    public static WasmValueType F64 => new(0x7C);

    /// <summary>128-bit vector.</summary>
    public static WasmValueType V128 => new(0x7B);

    /// <summary>Nullable reference to a function.</summary>
    public static WasmValueType FuncRef => new(0x70);

    /// <summary>Nullable reference to a host object.</summary>
    public static WasmValueType ExternRef => new(0x6F);

    /// <summary>Nullable reference to any internal object (<c>anyref</c>).</summary>
    public static WasmValueType AnyRef => new(0x6E);

    /// <summary>Nullable reference that <c>ref.eq</c> can compare (<c>eqref</c>).</summary>
    public static WasmValueType EqRef => new(0x6D);

    /// <summary>Nullable reference to a 31-bit integer (<c>i31ref</c>).</summary>
    public static WasmValueType I31Ref => new(0x6C);

    /// <summary>Nullable reference to any structure.</summary>
    public static WasmValueType StructRef => new(0x6B);

    /// <summary>Nullable reference to any array.</summary>
    public static WasmValueType ArrayRef => new(0x6A);

    /// <summary>Nullable reference to a WebAssembly exception.</summary>
    public static WasmValueType ExnRef => new(0x69);

    /// <summary>Whether this is a reference type.</summary>
    public bool IsReference => (uint)(_code - Bottom) <= 0x74 - Bottom;

    /// <summary>Whether this is a reference type that holds null.</summary>
    public bool IsNullable => IsReference && !_nonNull;

    internal byte Code => _code;

    /// <summary>The defined heap type, or null for a number or an abstract heap type.</summary>
    internal TypeDefinition? Definition => _definition;

    /// <summary>Whether a local or field of this type has a value before one is set.</summary>
    internal bool IsDefaultable => !_nonNull;

    internal static WasmValueType BottomReference => new(Bottom, true);

    /// <summary>The abstract heap type at the top of a reference type's hierarchy: any, func, extern or exn.</summary>
    internal byte Top => _code switch
    {
        0x70 or 0x73 => 0x70,
        0x6F or 0x72 => 0x6F,
        0x69 or 0x74 => 0x69,
        Bottom => Bottom,
        _ => 0x6E,
    };

    internal WasmValueType AsNonNull() => _definition is { } definition ? new(definition, true) : new(_code, true);

    internal WasmValueType AsNullable() => _definition is { } definition ? new(definition, false) : new(_code, false);

    /// <summary>Whether every value of this type is one of <paramref name="other"/> (specification section "Matching").</summary>
    internal bool Matches(WasmValueType other)
    {
        if (this == other)
        {
            return true;
        }

        if (!IsReference || !other.IsReference || (_nonNull == false && other._nonNull))
        {
            return false;
        }

        if (_code == Bottom)
        {
            return true;
        }

        if (other._definition is { } wanted)
        {
            return _definition is { } actual ? actual.IsSubtypeOf(wanted)
                : _code == (wanted.Kind == CompositeKind.Function ? 0x73 : 0x71);
        }

        return other._code switch
        {
            0x6E => Top == 0x6E,
            0x6D => _code is 0x6D or 0x6C or 0x6B or 0x6A or 0x71,
            0x6C or 0x6B or 0x6A => _code == other._code || _code == 0x71,
            0x70 => Top == 0x70,
            0x6F => Top == 0x6F,
            0x69 => Top == 0x69,
            _ => _code == other._code,
        };
    }

    /// <summary>Whether two types are the same.</summary>
    public static bool operator ==(WasmValueType left, WasmValueType right) =>
        left._code == right._code && left._nonNull == right._nonNull && ReferenceEquals(left._definition, right._definition);

    /// <summary>Whether two types differ.</summary>
    public static bool operator !=(WasmValueType left, WasmValueType right) => !(left == right);

    /// <inheritdoc/>
    public bool Equals(WasmValueType other) => this == other;

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is WasmValueType other && this == other;

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(_code, _nonNull, _definition?.Id);

    /// <summary>
    /// The name used by the text format, or <c>none</c> for the <c>default</c> instance. A defined heap type shows
    /// as <c>#</c> and a number that tells it from others in this process.
    /// </summary>
    public override string ToString()
    {
        if (_definition is { } definition)
        {
            return $"(ref {(_nonNull ? "" : "null ")}#{definition.Id})";
        }

        (string heap, string shorthand) = _code switch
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
        return heap.Length != 0 ? _nonNull ? $"(ref {heap})" : shorthand : _code switch
        {
            0x7F => "i32",
            0x7E => "i64",
            0x7D => "f32",
            0x7C => "f64",
            0x7B => "v128",
            _ => "none",
        };
    }
}

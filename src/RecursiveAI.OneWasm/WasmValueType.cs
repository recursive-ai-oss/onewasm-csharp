namespace RecursiveAI.OneWasm;

/// <summary>
/// The type of a WebAssembly value (specification section "Value Types"). The <c>default</c> instance is not a
/// type; it compares unequal to every type below.
/// </summary>
public readonly struct WasmValueType : IEquatable<WasmValueType>
{
    // The byte the binary format uses. Typed references will need a heap type beside it.
    private readonly byte _code;

    internal WasmValueType(byte code) => _code = code;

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

    /// <summary>Nullable reference to a WebAssembly exception.</summary>
    public static WasmValueType ExnRef => new(0x69);

    /// <summary>Whether this is a reference type.</summary>
    public bool IsReference => _code is 0x70 or 0x6F or 0x69;

    internal byte Code => _code;

    /// <summary>Whether two types are the same.</summary>
    public static bool operator ==(WasmValueType left, WasmValueType right) => left._code == right._code;

    /// <summary>Whether two types differ.</summary>
    public static bool operator !=(WasmValueType left, WasmValueType right) => left._code != right._code;

    /// <inheritdoc/>
    public bool Equals(WasmValueType other) => _code == other._code;

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is WasmValueType other && Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() => _code;

    /// <summary>The name used by the text format, or <c>none</c> for the <c>default</c> instance.</summary>
    public override string ToString() => _code switch
    {
        0x7F => "i32",
        0x7E => "i64",
        0x7D => "f32",
        0x7C => "f64",
        0x7B => "v128",
        0x70 => "funcref",
        0x6F => "externref",
        0x69 => "exnref",
        _ => "none",
    };
}

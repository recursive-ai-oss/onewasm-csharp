using System.Globalization;
using System.Runtime.Intrinsics;

namespace RecursiveAI.OneWasm;

/// <summary>
/// A typed WebAssembly value, as passed to and from functions, globals and tables. Floats keep their exact
/// bits, including NaN payloads. The <c>default</c> instance has no type and is not a value.
/// </summary>
public readonly struct WasmValue : IEquatable<WasmValue>
{
    private readonly ulong _low;
    private readonly ulong _high;
    private readonly object? _reference;

    private WasmValue(WasmValueType type, ulong low, ulong high = 0, object? reference = null)
    {
        Type = type;
        _low = low;
        _high = high;
        _reference = reference;
    }

    /// <summary>The value's type.</summary>
    public WasmValueType Type { get; }

    internal ulong RawLow => _low;

    internal ulong RawHigh => _high;

    internal object? Reference => _reference;

    /// <summary>A value from the bits and reference a slot holds; what the type does not use is dropped.</summary>
    internal static WasmValue FromRaw(WasmValueType type, ulong low, ulong high, object? reference) =>
        type.IsReference ? new(type, 0, 0, reference)
        : type == WasmValueType.V128 ? new(type, low, high)
        : new(type, type == WasmValueType.I32 || type == WasmValueType.F32 ? (uint)low : low);

    /// <summary>Makes an <c>i32</c>.</summary>
    public static WasmValue FromInt32(int value) => new(WasmValueType.I32, (uint)value);

    /// <summary>Makes an <c>i64</c>.</summary>
    public static WasmValue FromInt64(long value) => new(WasmValueType.I64, (ulong)value);

    /// <summary>Makes an <c>f32</c>.</summary>
    public static WasmValue FromSingle(float value) => new(WasmValueType.F32, BitConverter.SingleToUInt32Bits(value));

    /// <summary>Makes an <c>f64</c>.</summary>
    public static WasmValue FromDouble(double value) => new(WasmValueType.F64, BitConverter.DoubleToUInt64Bits(value));

    /// <summary>Makes a <c>v128</c>.</summary>
    public static WasmValue FromVector128(Vector128<byte> value)
    {
        Vector128<ulong> halves = value.AsUInt64();
        return new(WasmValueType.V128, halves.GetElement(0), halves.GetElement(1));
    }

    /// <summary>Makes a <c>funcref</c>; null is the null reference.</summary>
    public static WasmValue FromFunction(WasmFunction? function) => new(WasmValueType.FuncRef, 0, 0, function);

    /// <summary>Makes an <c>externref</c>; null is the null reference.</summary>
    public static WasmValue FromExternal(object? value) => new(WasmValueType.ExternRef, 0, 0, value);

    /// <summary>
    /// Makes a value of a reference type; null is the null reference. Whether the object suits the type is
    /// checked where the value is passed to a store.
    /// </summary>
    /// <exception cref="ArgumentException">The type is not a reference type.</exception>
    public static WasmValue FromReference(WasmValueType type, object? value) => type.IsReference
        ? new(type, 0, 0, value)
        : throw new ArgumentException($"{type} is not a reference type.", nameof(type));

    /// <summary>An <c>exnref</c>; null is the null reference.</summary>
    public static WasmValue FromException(WasmThrownException? exception) => new(WasmValueType.ExnRef, 0, 0, exception);

    /// <summary>The zero or null value of a type.</summary>
    public static WasmValue Default(WasmValueType type) => new(type, 0);

    /// <summary>Makes an <c>i32</c>.</summary>
    public static implicit operator WasmValue(int value) => FromInt32(value);

    /// <summary>Makes an <c>i64</c>.</summary>
    public static implicit operator WasmValue(long value) => FromInt64(value);

    /// <summary>Makes an <c>f32</c>.</summary>
    public static implicit operator WasmValue(float value) => FromSingle(value);

    /// <summary>Makes an <c>f64</c>.</summary>
    public static implicit operator WasmValue(double value) => FromDouble(value);

    /// <summary>Whether two values have the same type, bits and referenced object.</summary>
    public static bool operator ==(WasmValue left, WasmValue right) => left.Equals(right);

    /// <summary>Whether two values differ in type, bits or referenced object.</summary>
    public static bool operator !=(WasmValue left, WasmValue right) => !left.Equals(right);

    /// <summary>The value of an <c>i32</c>.</summary>
    /// <exception cref="InvalidOperationException">The value has another type.</exception>
    public int AsInt32() => (int)Require(WasmValueType.I32)._low;

    /// <summary>The value of an <c>i64</c>.</summary>
    /// <exception cref="InvalidOperationException">The value has another type.</exception>
    public long AsInt64() => (long)Require(WasmValueType.I64)._low;

    /// <summary>The value of an <c>f32</c>.</summary>
    /// <exception cref="InvalidOperationException">The value has another type.</exception>
    public float AsSingle() => BitConverter.UInt32BitsToSingle((uint)Require(WasmValueType.F32)._low);

    /// <summary>The value of an <c>f64</c>.</summary>
    /// <exception cref="InvalidOperationException">The value has another type.</exception>
    public double AsDouble() => BitConverter.UInt64BitsToDouble(Require(WasmValueType.F64)._low);

    /// <summary>The value of a <c>v128</c>.</summary>
    /// <exception cref="InvalidOperationException">The value has another type.</exception>
    public Vector128<byte> AsVector128()
    {
        Require(WasmValueType.V128);
        return Vector128.Create(_low, _high).AsByte();
    }

    /// <summary>The function of a <c>funcref</c>, or null.</summary>
    /// <exception cref="InvalidOperationException">The value has another type.</exception>
    public WasmFunction? AsFunction() => (WasmFunction?)Require(WasmValueType.FuncRef.Code)._reference;

    /// <summary>The exception an <c>exnref</c> refers to, or null.</summary>
    /// <exception cref="InvalidOperationException">The value is not an <c>exnref</c>.</exception>
    public WasmThrownException? AsException() => (WasmThrownException?)Require(WasmValueType.ExnRef.Code)._reference;

    /// <summary>The object of an <c>externref</c>, or null.</summary>
    /// <exception cref="InvalidOperationException">The value has another type.</exception>
    public object? AsExternal() => Require(WasmValueType.ExternRef.Code)._reference;

    /// <summary>
    /// The object of any reference, or null. Functions are <see cref="WasmFunction"/>; structures, arrays and
    /// i31 values are opaque objects.
    /// </summary>
    /// <exception cref="InvalidOperationException">The value is not a reference.</exception>
    public object? AsReference() => Type.IsReference
        ? _reference
        : throw new InvalidOperationException($"The value is {Type}, not a reference.");

    /// <inheritdoc/>
    public bool Equals(WasmValue other) =>
        Type == other.Type && _low == other._low && _high == other._high && ReferenceEquals(_reference, other._reference);

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is WasmValue other && Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(Type, _low, _high, _reference);

    /// <summary>The type and the raw bits, for diagnostics.</summary>
    public override string ToString() => Type.IsReference
        ? $"{Type}:{(_reference is null ? "null" : "object")}"
        : string.Create(CultureInfo.InvariantCulture, $"{Type}:0x{_high:X}:{_low:X}");

    // A reference of the hierarchy under that type.
    private WasmValue Require(byte top) => Type.IsReference && Type.Top == top
        ? this
        : throw new InvalidOperationException($"The value is {Type}, not a reference to {new WasmValueType(top)}.");

    private WasmValue Require(WasmValueType type) =>
        Type == type ? this : throw new InvalidOperationException($"The value is {Type}, not {type}.");
}

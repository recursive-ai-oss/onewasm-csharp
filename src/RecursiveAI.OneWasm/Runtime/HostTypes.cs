using System.Runtime.Intrinsics;

namespace RecursiveAI.OneWasm.Runtime;

/// <summary>The .NET types a typed host function may use.</summary>
internal static class HostTypes
{
    public static WasmValueType TypeOf<T>() =>
        typeof(T) == typeof(int) ? WasmValueType.I32
        : typeof(T) == typeof(long) ? WasmValueType.I64
        : typeof(T) == typeof(float) ? WasmValueType.F32
        : typeof(T) == typeof(double) ? WasmValueType.F64
        : typeof(T) == typeof(Vector128<byte>) ? WasmValueType.V128
        : typeof(T) == typeof(WasmFunction) ? WasmValueType.FuncRef
        : typeof(T) == typeof(object) ? WasmValueType.ExternRef
        : throw new ArgumentException($"{typeof(T)} is not a WebAssembly type.");

    public static T From<T>(in WasmValue value) =>
        typeof(T) == typeof(int) ? (T)(object)value.AsInt32()
        : typeof(T) == typeof(long) ? (T)(object)value.AsInt64()
        : typeof(T) == typeof(float) ? (T)(object)value.AsSingle()
        : typeof(T) == typeof(double) ? (T)(object)value.AsDouble()
        : typeof(T) == typeof(Vector128<byte>) ? (T)(object)value.AsVector128()
        : (T)value.Reference!;

    public static WasmValue To<T>(T value) =>
        typeof(T) == typeof(int) ? WasmValue.FromInt32((int)(object)value!)
        : typeof(T) == typeof(long) ? WasmValue.FromInt64((long)(object)value!)
        : typeof(T) == typeof(float) ? WasmValue.FromSingle((float)(object)value!)
        : typeof(T) == typeof(double) ? WasmValue.FromDouble((double)(object)value!)
        : typeof(T) == typeof(Vector128<byte>) ? WasmValue.FromVector128((Vector128<byte>)(object)value!)
        : typeof(T) == typeof(WasmFunction) ? WasmValue.FromFunction((WasmFunction?)(object?)value)
        : WasmValue.FromExternal(value);
}

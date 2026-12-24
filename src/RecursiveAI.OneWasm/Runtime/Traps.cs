using System.Diagnostics.CodeAnalysis;

namespace RecursiveAI.OneWasm.Runtime;

/// <summary>Throwing is kept out of line, so that the code around a check stays small.</summary>
internal static class Traps
{
    [DoesNotReturn]
    public static void Throw(WasmTrapKind kind) => throw new WasmTrapException(kind, kind switch
    {
        WasmTrapKind.Unreachable => "unreachable",
        WasmTrapKind.MemoryOutOfBounds => "out of bounds memory access",
        WasmTrapKind.TableOutOfBounds => "out of bounds table access",
        WasmTrapKind.UndefinedElement => "undefined element",
        WasmTrapKind.UninitializedElement => "uninitialized element",
        WasmTrapKind.IndirectCallTypeMismatch => "indirect call type mismatch",
        WasmTrapKind.IntegerDivideByZero => "integer divide by zero",
        WasmTrapKind.IntegerOverflow => "integer overflow",
        WasmTrapKind.InvalidConversionToInteger => "invalid conversion to integer",
        WasmTrapKind.NullReference => "null reference",
        WasmTrapKind.CastFailure => "cast failure",
        WasmTrapKind.ArrayOutOfBounds => "out of bounds array access",
        WasmTrapKind.UnalignedAtomic => "unaligned atomic",
        WasmTrapKind.ExpectedSharedMemory => "expected shared memory",
        WasmTrapKind.WaitNotAllowed => "atomics wait is not allowed here",
        _ => "trap",
    });

    [DoesNotReturn]
    public static void Limit(WasmLimitKind kind, string message) => throw new WasmLimitException(kind, message);
}

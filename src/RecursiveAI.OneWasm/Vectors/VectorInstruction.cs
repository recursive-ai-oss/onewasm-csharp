using V = System.Runtime.Intrinsics.Vector128<byte>;

namespace RecursiveAI.OneWasm.Vectors;

/// <summary>
/// What a vector instruction takes, gives and has after its opcode. Operands are listed bottom of the stack
/// first; <c>T</c> is <see cref="VectorInstruction.Scalar"/>.
/// </summary>
internal enum VectorShape : byte
{
    /// <summary>(i32) to v128, with a memory argument.</summary>
    Load,

    /// <summary>(i32 v128) to nothing, with a memory argument.</summary>
    Store,

    /// <summary>(i32 v128) to v128, with a memory argument and a lane.</summary>
    LoadLane,

    /// <summary>(i32 v128) to nothing, with a memory argument and a lane.</summary>
    StoreLane,

    /// <summary>() to v128, with its 16 bytes.</summary>
    Const,

    /// <summary>(v128 v128) to v128, with 16 lane indexes.</summary>
    Shuffle,

    /// <summary>(T) to v128.</summary>
    Splat,

    /// <summary>(v128) to T, with a lane.</summary>
    Extract,

    /// <summary>(v128 T) to v128, with a lane.</summary>
    Replace,

    /// <summary>(v128) to v128.</summary>
    Unary,

    /// <summary>(v128 v128) to v128.</summary>
    Binary,

    /// <summary>(v128 v128 v128) to v128.</summary>
    Ternary,

    /// <summary>(v128) to i32.</summary>
    Test,

    /// <summary>(v128 i32) to v128.</summary>
    Shift,
}

/// <summary>One entry of the <see cref="VectorTable"/>.</summary>
internal sealed class VectorInstruction
{
    public required int Code { get; init; }

    /// <summary>The name in the text format.</summary>
    public required string Name { get; init; }

    public required VectorShape Shape { get; init; }

    /// <summary>The type a lane is read or written as, for splat, extract and replace.</summary>
    public WasmValueType Scalar { get; init; }

    /// <summary>For memory accesses, the natural alignment as a power of two: they touch 1 &lt;&lt; Align bytes.</summary>
    public int Align { get; init; }

    /// <summary>How many lanes a lane immediate chooses from.</summary>
    public int Lanes { get; init; }

    /// <summary>
    /// The computation, a delegate by shape: Unary and Load <c>Func&lt;V, V&gt;</c> (a load's argument is the
    /// bytes read, the rest zero), Binary <c>Func&lt;V, V, V&gt;</c>, Ternary <c>Func&lt;V, V, V, V&gt;</c>, Test
    /// <c>Func&lt;V, int&gt;</c>, Shift <c>Func&lt;V, int, V&gt;</c>, Splat <c>Func&lt;ulong, V&gt;</c>, Extract
    /// <c>Func&lt;V, int, ulong&gt;</c>, Replace <c>Func&lt;V, int, ulong, V&gt;</c>; V is <c>Vector128&lt;byte&gt;</c> and a
    /// scalar is its bits as a stack slot holds them. Null for the other shapes.
    /// </summary>
    public Delegate? Operation { get; init; }

    /// <summary>The types it pops, bottom first.</summary>
    public ReadOnlySpan<WasmValueType> Parameters => Shape switch
    {
        VectorShape.Load => Types.Address,
        VectorShape.Store or VectorShape.StoreLane or VectorShape.LoadLane => Types.AddressVector,
        VectorShape.Const => default,
        VectorShape.Splat => Scalar == WasmValueType.I32 ? Types.Address
            : Scalar == WasmValueType.I64 ? Types.Long : Scalar == WasmValueType.F32 ? Types.Single : Types.Double,
        VectorShape.Replace => Scalar == WasmValueType.I32 ? Types.VectorInt
            : Scalar == WasmValueType.I64 ? Types.VectorLong : Scalar == WasmValueType.F32 ? Types.VectorSingle : Types.VectorDouble,
        VectorShape.Shift => Types.VectorInt,
        VectorShape.Binary or VectorShape.Shuffle => Types.Two,
        VectorShape.Ternary => Types.Three,
        _ => Types.One,
    };

    /// <summary>The type it pushes, or <c>default</c> for a store.</summary>
    public WasmValueType Result => Shape switch
    {
        VectorShape.Store or VectorShape.StoreLane => default,
        VectorShape.Test => WasmValueType.I32,
        VectorShape.Extract => Scalar,
        _ => WasmValueType.V128,
    };

    private static class Types
    {
        public static readonly WasmValueType[] Address = [WasmValueType.I32];
        public static readonly WasmValueType[] Long = [WasmValueType.I64];
        public static readonly WasmValueType[] Single = [WasmValueType.F32];
        public static readonly WasmValueType[] Double = [WasmValueType.F64];
        public static readonly WasmValueType[] AddressVector = [WasmValueType.I32, WasmValueType.V128];
        public static readonly WasmValueType[] One = [WasmValueType.V128];
        public static readonly WasmValueType[] Two = [WasmValueType.V128, WasmValueType.V128];
        public static readonly WasmValueType[] Three = [WasmValueType.V128, WasmValueType.V128, WasmValueType.V128];
        public static readonly WasmValueType[] VectorInt = [WasmValueType.V128, WasmValueType.I32];
        public static readonly WasmValueType[] VectorLong = [WasmValueType.V128, WasmValueType.I64];
        public static readonly WasmValueType[] VectorSingle = [WasmValueType.V128, WasmValueType.F32];
        public static readonly WasmValueType[] VectorDouble = [WasmValueType.V128, WasmValueType.F64];
    }
}

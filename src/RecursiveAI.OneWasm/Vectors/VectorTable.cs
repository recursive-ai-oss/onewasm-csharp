using System.Numerics;
using static RecursiveAI.OneWasm.Vectors.VectorMath;
using V = System.Runtime.Intrinsics.Vector128<byte>;

namespace RecursiveAI.OneWasm.Vectors;

/// <summary>
/// Every vector instruction of the standard, relaxed ones included (specification sections "Vector
/// Instructions" and "Numerics"): its number after the 0xFD prefix, text name, shape and computation. The
/// decoder, the text format and both tiers read it. The computations are the static methods of
/// <see cref="VectorMath"/>.
/// </summary>
internal static class VectorTable
{
    private static readonly VectorInstruction?[] ByCode = Build();

    public static IEnumerable<VectorInstruction> All => ByCode.OfType<VectorInstruction>();

    public static VectorInstruction? Find(uint code) => code < (uint)ByCode.Length ? ByCode[code] : null;

    /// <summary>The entry of a code that <see cref="Find"/> has already accepted.</summary>
    public static VectorInstruction Get(int code) => ByCode[code]!;

    private static VectorInstruction?[] Build()
    {
        var table = new VectorInstruction?[0x114];

        void Add(int code, string name, VectorShape shape, Delegate? operation = null,
            WasmValueType scalar = default, int align = 0, int lanes = 0)
        {
            if (table[code] is not null)
            {
                throw new InvalidOperationException($"Two vector instructions have the code {code}.");
            }

            table[code] = new VectorInstruction
            {
                Code = code,
                Name = name,
                Shape = shape,
                Operation = operation,
                Scalar = scalar,
                Align = align,
                Lanes = lanes,
            };
        }

        void Unary(int code, string name, Func<V, V> operation) => Add(code, name, VectorShape.Unary, operation);
        void Binary(int code, string name, Func<V, V, V> operation) => Add(code, name, VectorShape.Binary, operation);
        void Ternary(int code, string name, Func<V, V, V, V> operation) => Add(code, name, VectorShape.Ternary, operation);
        void Test(int code, string name, Func<V, int> operation) => Add(code, name, VectorShape.Test, operation);
        void Shift(int code, string name, Func<V, int, V> operation) => Add(code, name, VectorShape.Shift, operation);
        void Load(int code, string name, int align, Func<V, V> operation) =>
            Add(code, name, VectorShape.Load, operation, align: align);
        void Splat(int code, string name, WasmValueType scalar, Func<ulong, V> operation) =>
            Add(code, name, VectorShape.Splat, operation, scalar);
        void Extract(int code, string name, WasmValueType scalar, int lanes, Func<V, int, ulong> operation) =>
            Add(code, name, VectorShape.Extract, operation, scalar, lanes: lanes);
        void Replace(int code, string name, WasmValueType scalar, int lanes, Func<V, int, ulong, V> operation) =>
            Add(code, name, VectorShape.Replace, operation, scalar, lanes: lanes);

        WasmValueType i32 = WasmValueType.I32;
        WasmValueType i64 = WasmValueType.I64;
        WasmValueType f32 = WasmValueType.F32;
        WasmValueType f64 = WasmValueType.F64;

        // Memory.
        Load(0, "v128.load", 4, Same);
        Load(1, "v128.load8x8_s", 3, Load8x8S);
        Load(2, "v128.load8x8_u", 3, Load8x8U);
        Load(3, "v128.load16x4_s", 3, Load16x4S);
        Load(4, "v128.load16x4_u", 3, Load16x4U);
        Load(5, "v128.load32x2_s", 3, Load32x2S);
        Load(6, "v128.load32x2_u", 3, Load32x2U);
        Load(7, "v128.load8_splat", 0, Load8Splat);
        Load(8, "v128.load16_splat", 1, Load16Splat);
        Load(9, "v128.load32_splat", 2, Load32Splat);
        Load(10, "v128.load64_splat", 3, Load64Splat);
        Load(92, "v128.load32_zero", 2, Same);
        Load(93, "v128.load64_zero", 3, Same);
        Add(11, "v128.store", VectorShape.Store, align: 4);
        for (int align = 0; align < 4; align++)
        {
            int bits = 8 << align;
            Add(84 + align, $"v128.load{bits}_lane", VectorShape.LoadLane, align: align, lanes: 16 >> align);
            Add(88 + align, $"v128.store{bits}_lane", VectorShape.StoreLane, align: align, lanes: 16 >> align);
        }

        // Lanes.
        Add(12, "v128.const", VectorShape.Const);
        Add(13, "i8x16.shuffle", VectorShape.Shuffle);
        Binary(14, "i8x16.swizzle", Swizzle);
        Splat(15, "i8x16.splat", i32, Splat8);
        Splat(16, "i16x8.splat", i32, Splat16);
        Splat(17, "i32x4.splat", i32, Splat32);
        Splat(18, "i64x2.splat", i64, Splat64);
        Splat(19, "f32x4.splat", f32, Splat32);
        Splat(20, "f64x2.splat", f64, Splat64);
        Extract(21, "i8x16.extract_lane_s", i32, 16, Extract8S);
        Extract(22, "i8x16.extract_lane_u", i32, 16, Extract8U);
        Replace(23, "i8x16.replace_lane", i32, 16, Replace8);
        Extract(24, "i16x8.extract_lane_s", i32, 8, Extract16S);
        Extract(25, "i16x8.extract_lane_u", i32, 8, Extract16U);
        Replace(26, "i16x8.replace_lane", i32, 8, Replace16);
        Extract(27, "i32x4.extract_lane", i32, 4, Extract32);
        Replace(28, "i32x4.replace_lane", i32, 4, Replace32);
        Extract(29, "i64x2.extract_lane", i64, 2, Extract64);
        Replace(30, "i64x2.replace_lane", i64, 2, Replace64);
        Extract(31, "f32x4.extract_lane", f32, 4, Extract32);
        Replace(32, "f32x4.replace_lane", f32, 4, Replace32);
        Extract(33, "f64x2.extract_lane", f64, 2, Extract64);
        Replace(34, "f64x2.replace_lane", f64, 2, Replace64);

        // Comparisons.
        Comparisons<sbyte, byte>(35, "i8x16");
        Comparisons<short, ushort>(45, "i16x8");
        Comparisons<int, uint>(55, "i32x4");
        FloatComparisons<float>(65, "f32x4");
        FloatComparisons<double>(71, "f64x2");
        Binary(214, "i64x2.eq", Equal<long>);
        Binary(215, "i64x2.ne", NotEqual<long>);
        Binary(216, "i64x2.lt_s", Less<long>);
        Binary(217, "i64x2.gt_s", Greater<long>);
        Binary(218, "i64x2.le_s", LessOrEqual<long>);
        Binary(219, "i64x2.ge_s", GreaterOrEqual<long>);

        // Bits.
        Unary(77, "v128.not", Not);
        Binary(78, "v128.and", And);
        Binary(79, "v128.andnot", AndNot);
        Binary(80, "v128.or", Or);
        Binary(81, "v128.xor", Xor);
        Ternary(82, "v128.bitselect", BitSelect);
        Test(83, "v128.any_true", AnyTrue);

        // Integers.
        Integers<sbyte>(96, "i8x16");
        Integers<short>(128, "i16x8");
        Integers<int>(160, "i32x4");
        Integers<long>(192, "i64x2");
        Unary(98, "i8x16.popcnt", PopCount);
        Shift(107, "i8x16.shl", ShiftLeft8);
        Shift(108, "i8x16.shr_s", ShiftRight8S);
        Shift(109, "i8x16.shr_u", ShiftRight8U);
        Shift(139, "i16x8.shl", ShiftLeft16);
        Shift(140, "i16x8.shr_s", ShiftRight16S);
        Shift(141, "i16x8.shr_u", ShiftRight16U);
        Shift(171, "i32x4.shl", ShiftLeft32);
        Shift(172, "i32x4.shr_s", ShiftRight32S);
        Shift(173, "i32x4.shr_u", ShiftRight32U);
        Shift(203, "i64x2.shl", ShiftLeft64);
        Shift(204, "i64x2.shr_s", ShiftRight64S);
        Shift(205, "i64x2.shr_u", ShiftRight64U);
        Saturating<sbyte, byte>(111, "i8x16");
        Saturating<short, ushort>(143, "i16x8");
        MinimumMaximum<sbyte, byte>(118, "i8x16");
        MinimumMaximum<short, ushort>(150, "i16x8");
        MinimumMaximum<int, uint>(182, "i32x4");
        Binary(149, "i16x8.mul", Multiply<short>);
        Binary(181, "i32x4.mul", Multiply<int>);
        Binary(213, "i64x2.mul", Multiply<long>);
        Binary(123, "i8x16.avgr_u", Average8);
        Binary(155, "i16x8.avgr_u", Average16);
        Binary(101, "i8x16.narrow_i16x8_s", Narrow16S);
        Binary(102, "i8x16.narrow_i16x8_u", Narrow16U);
        Binary(133, "i16x8.narrow_i32x4_s", Narrow32S);
        Binary(134, "i16x8.narrow_i32x4_u", Narrow32U);
        Unary(135, "i16x8.extend_low_i8x16_s", ExtendLow8S);
        Unary(136, "i16x8.extend_high_i8x16_s", ExtendHigh8S);
        Unary(137, "i16x8.extend_low_i8x16_u", ExtendLow8U);
        Unary(138, "i16x8.extend_high_i8x16_u", ExtendHigh8U);
        Unary(167, "i32x4.extend_low_i16x8_s", ExtendLow16S);
        Unary(168, "i32x4.extend_high_i16x8_s", ExtendHigh16S);
        Unary(169, "i32x4.extend_low_i16x8_u", ExtendLow16U);
        Unary(170, "i32x4.extend_high_i16x8_u", ExtendHigh16U);
        Unary(199, "i64x2.extend_low_i32x4_s", ExtendLow32S);
        Unary(200, "i64x2.extend_high_i32x4_s", ExtendHigh32S);
        Unary(201, "i64x2.extend_low_i32x4_u", ExtendLow32U);
        Unary(202, "i64x2.extend_high_i32x4_u", ExtendHigh32U);
        Binary(156, "i16x8.extmul_low_i8x16_s", MultiplyLow8S);
        Binary(157, "i16x8.extmul_high_i8x16_s", MultiplyHigh8S);
        Binary(158, "i16x8.extmul_low_i8x16_u", MultiplyLow8U);
        Binary(159, "i16x8.extmul_high_i8x16_u", MultiplyHigh8U);
        Binary(188, "i32x4.extmul_low_i16x8_s", MultiplyLow16S);
        Binary(189, "i32x4.extmul_high_i16x8_s", MultiplyHigh16S);
        Binary(190, "i32x4.extmul_low_i16x8_u", MultiplyLow16U);
        Binary(191, "i32x4.extmul_high_i16x8_u", MultiplyHigh16U);
        Binary(220, "i64x2.extmul_low_i32x4_s", MultiplyLow32S);
        Binary(221, "i64x2.extmul_high_i32x4_s", MultiplyHigh32S);
        Binary(222, "i64x2.extmul_low_i32x4_u", MultiplyLow32U);
        Binary(223, "i64x2.extmul_high_i32x4_u", MultiplyHigh32U);
        Unary(124, "i16x8.extadd_pairwise_i8x16_s", AddPairwise8S);
        Unary(125, "i16x8.extadd_pairwise_i8x16_u", AddPairwise8U);
        Unary(126, "i32x4.extadd_pairwise_i16x8_s", AddPairwise16S);
        Unary(127, "i32x4.extadd_pairwise_i16x8_u", AddPairwise16U);
        Binary(186, "i32x4.dot_i16x8_s", Dot16);
        Binary(130, "i16x8.q15mulr_sat_s", Q15);

        // Floats.
        Floats<float>(224, "f32x4");
        Floats<double>(236, "f64x2");
        Unary(227, "f32x4.sqrt", SqrtSingle);
        Unary(239, "f64x2.sqrt", SqrtDouble);
        Unary(103, "f32x4.ceil", CeilingSingle);
        Unary(104, "f32x4.floor", FloorSingle);
        Unary(105, "f32x4.trunc", TruncateSingle);
        Unary(106, "f32x4.nearest", NearestSingle);
        Unary(116, "f64x2.ceil", CeilingDouble);
        Unary(117, "f64x2.floor", FloorDouble);
        Unary(122, "f64x2.trunc", TruncateDouble);
        Unary(148, "f64x2.nearest", NearestDouble);

        // Conversions.
        Unary(94, "f32x4.demote_f64x2_zero", Demote);
        Unary(95, "f64x2.promote_low_f32x4", Promote);
        Unary(248, "i32x4.trunc_sat_f32x4_s", TruncateSigned);
        Unary(249, "i32x4.trunc_sat_f32x4_u", TruncateUnsigned);
        Unary(250, "f32x4.convert_i32x4_s", ConvertSigned);
        Unary(251, "f32x4.convert_i32x4_u", ConvertUnsigned);
        Unary(252, "i32x4.trunc_sat_f64x2_s_zero", TruncateSignedZero);
        Unary(253, "i32x4.trunc_sat_f64x2_u_zero", TruncateUnsignedZero);
        Unary(254, "f64x2.convert_low_i32x4_s", ConvertLowSigned);
        Unary(255, "f64x2.convert_low_i32x4_u", ConvertLowUnsigned);

        // Relaxed instructions (specification section "Relaxed Operations"): swizzle gives 0 past the end,
        // truncation saturates, multiply-add is not fused, lane selection is bitwise, minimum and maximum are
        // the ordinary ones, and both dot products and the Q15 product saturate with signed operands.
        Binary(256, "i8x16.relaxed_swizzle", Swizzle);
        Unary(257, "i32x4.relaxed_trunc_f32x4_s", TruncateSigned);
        Unary(258, "i32x4.relaxed_trunc_f32x4_u", TruncateUnsigned);
        Unary(259, "i32x4.relaxed_trunc_f64x2_s_zero", TruncateSignedZero);
        Unary(260, "i32x4.relaxed_trunc_f64x2_u_zero", TruncateUnsignedZero);
        MultiplyAdds<float>(261, "f32x4");
        MultiplyAdds<double>(263, "f64x2");
        for (int i = 0; i < 4; i++)
        {
            Ternary(265 + i, $"i{8 << i}x{16 >> i}.relaxed_laneselect", BitSelect);
        }

        Binary(269, "f32x4.relaxed_min", FloatMinimum<float>);
        Binary(270, "f32x4.relaxed_max", FloatMaximum<float>);
        Binary(271, "f64x2.relaxed_min", FloatMinimum<double>);
        Binary(272, "f64x2.relaxed_max", FloatMaximum<double>);
        Binary(273, "i16x8.relaxed_q15mulr_s", Q15);
        Binary(274, "i16x8.relaxed_dot_i8x16_i7x16_s", RelaxedDot);
        Ternary(275, "i32x4.relaxed_dot_i8x16_i7x16_add_s", RelaxedDotAdd);

        return table;

        void Comparisons<TSigned, TUnsigned>(int code, string shape)
        {
            Binary(code, $"{shape}.eq", Equal<TSigned>);
            Binary(code + 1, $"{shape}.ne", NotEqual<TSigned>);
            Binary(code + 2, $"{shape}.lt_s", Less<TSigned>);
            Binary(code + 3, $"{shape}.lt_u", Less<TUnsigned>);
            Binary(code + 4, $"{shape}.gt_s", Greater<TSigned>);
            Binary(code + 5, $"{shape}.gt_u", Greater<TUnsigned>);
            Binary(code + 6, $"{shape}.le_s", LessOrEqual<TSigned>);
            Binary(code + 7, $"{shape}.le_u", LessOrEqual<TUnsigned>);
            Binary(code + 8, $"{shape}.ge_s", GreaterOrEqual<TSigned>);
            Binary(code + 9, $"{shape}.ge_u", GreaterOrEqual<TUnsigned>);
        }

        void FloatComparisons<T>(int code, string shape)
        {
            Binary(code, $"{shape}.eq", Equal<T>);
            Binary(code + 1, $"{shape}.ne", NotEqual<T>);
            Binary(code + 2, $"{shape}.lt", Less<T>);
            Binary(code + 3, $"{shape}.gt", Greater<T>);
            Binary(code + 4, $"{shape}.le", LessOrEqual<T>);
            Binary(code + 5, $"{shape}.ge", GreaterOrEqual<T>);
        }

        // abs, neg, all_true, bitmask, add and sub sit at the same places in each block of integer codes.
        void Integers<T>(int code, string shape)
            where T : INumberBase<T>
        {
            Unary(code, $"{shape}.abs", Abs<T>);
            Unary(code + 1, $"{shape}.neg", Negate<T>);
            Test(code + 3, $"{shape}.all_true", AllTrue<T>);
            Test(code + 4, $"{shape}.bitmask", Bitmask<T>);
            int add = code == 96 ? 110 : code + 14;
            Binary(add, $"{shape}.add", Add<T>);
            Binary(add + 3, $"{shape}.sub", Subtract<T>);
        }

        void Saturating<TSigned, TUnsigned>(int code, string shape)
        {
            Binary(code, $"{shape}.add_sat_s", AddSaturate<TSigned>);
            Binary(code + 1, $"{shape}.add_sat_u", AddSaturate<TUnsigned>);
            Binary(code + 3, $"{shape}.sub_sat_s", SubtractSaturate<TSigned>);
            Binary(code + 4, $"{shape}.sub_sat_u", SubtractSaturate<TUnsigned>);
        }

        void MinimumMaximum<TSigned, TUnsigned>(int code, string shape)
        {
            Binary(code, $"{shape}.min_s", Minimum<TSigned>);
            Binary(code + 1, $"{shape}.min_u", Minimum<TUnsigned>);
            Binary(code + 2, $"{shape}.max_s", Maximum<TSigned>);
            Binary(code + 3, $"{shape}.max_u", Maximum<TUnsigned>);
        }

        void Floats<T>(int code, string shape)
            where T : IBinaryFloatingPointIeee754<T>
        {
            Unary(code, $"{shape}.abs", FloatAbs<T>);
            Unary(code + 1, $"{shape}.neg", FloatNegate<T>);
            Binary(code + 4, $"{shape}.add", FloatAdd<T>);
            Binary(code + 5, $"{shape}.sub", FloatSubtract<T>);
            Binary(code + 6, $"{shape}.mul", FloatMultiply<T>);
            Binary(code + 7, $"{shape}.div", FloatDivide<T>);
            Binary(code + 8, $"{shape}.min", FloatMinimum<T>);
            Binary(code + 9, $"{shape}.max", FloatMaximum<T>);
            Binary(code + 10, $"{shape}.pmin", PseudoMinimum<T>);
            Binary(code + 11, $"{shape}.pmax", PseudoMaximum<T>);
        }

        void MultiplyAdds<T>(int code, string shape)
            where T : IBinaryFloatingPointIeee754<T>
        {
            Ternary(code, $"{shape}.relaxed_madd", MultiplyAdd<T>);
            Ternary(code + 1, $"{shape}.relaxed_nmadd", NegatedMultiplyAdd<T>);
        }
    }
}

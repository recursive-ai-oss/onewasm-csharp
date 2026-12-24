using System.Numerics;
using System.Runtime.Intrinsics;
using V = System.Runtime.Intrinsics.Vector128<byte>;

namespace RecursiveAI.OneWasm.Vectors;

/// <summary>
/// Every vector instruction of the standard, relaxed ones included (specification sections "Vector
/// Instructions" and "Numerics"): its number after the 0xFD prefix, text name, shape and computation. The
/// decoder, the text format and the interpreter all read it. Results follow the deterministic profile: a NaN
/// that arithmetic makes is the positive canonical one, and each relaxed instruction has the first behaviour
/// its definition lists. Only portable <see cref="Vector128"/> operations are used, so every processor gives
/// the same bits.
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
        Load(0, "v128.load", 4, static a => a);
        Load(1, "v128.load8x8_s", 3, static a => Vector128.WidenLower(a.AsSByte()).AsByte());
        Load(2, "v128.load8x8_u", 3, static a => Vector128.WidenLower(a).AsByte());
        Load(3, "v128.load16x4_s", 3, static a => Vector128.WidenLower(a.AsInt16()).AsByte());
        Load(4, "v128.load16x4_u", 3, static a => Vector128.WidenLower(a.AsUInt16()).AsByte());
        Load(5, "v128.load32x2_s", 3, static a => Vector128.WidenLower(a.AsInt32()).AsByte());
        Load(6, "v128.load32x2_u", 3, static a => Vector128.WidenLower(a.AsUInt32()).AsByte());
        Load(7, "v128.load8_splat", 0, static a => Vector128.Create(a.GetElement(0)));
        Load(8, "v128.load16_splat", 1, static a => Vector128.Create(a.AsUInt16().GetElement(0)).AsByte());
        Load(9, "v128.load32_splat", 2, static a => Vector128.Create(a.AsUInt32().GetElement(0)).AsByte());
        Load(10, "v128.load64_splat", 3, static a => Vector128.Create(a.AsUInt64().GetElement(0)).AsByte());
        Load(92, "v128.load32_zero", 2, static a => a);
        Load(93, "v128.load64_zero", 3, static a => a);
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

        // Shuffle gives 0 for an index past the last lane, as swizzle must.
        Binary(14, "i8x16.swizzle", static (a, b) => Vector128.Shuffle(a, b));
        Splat(15, "i8x16.splat", i32, static x => Vector128.Create((byte)x));
        Splat(16, "i16x8.splat", i32, static x => Vector128.Create((ushort)x).AsByte());
        Splat(17, "i32x4.splat", i32, static x => Vector128.Create((uint)x).AsByte());
        Splat(18, "i64x2.splat", i64, static x => Vector128.Create(x).AsByte());
        Splat(19, "f32x4.splat", f32, static x => Vector128.Create((uint)x).AsByte());
        Splat(20, "f64x2.splat", f64, static x => Vector128.Create(x).AsByte());
        Extract(21, "i8x16.extract_lane_s", i32, 16, static (a, lane) => (uint)a.AsSByte().GetElement(lane));
        Extract(22, "i8x16.extract_lane_u", i32, 16, static (a, lane) => a.GetElement(lane));
        Replace(23, "i8x16.replace_lane", i32, 16, static (a, lane, x) => a.WithElement(lane, (byte)x));
        Extract(24, "i16x8.extract_lane_s", i32, 8, static (a, lane) => (uint)a.AsInt16().GetElement(lane));
        Extract(25, "i16x8.extract_lane_u", i32, 8, static (a, lane) => a.AsUInt16().GetElement(lane));
        Replace(26, "i16x8.replace_lane", i32, 8, static (a, lane, x) => a.AsUInt16().WithElement(lane, (ushort)x).AsByte());
        Extract(27, "i32x4.extract_lane", i32, 4, static (a, lane) => a.AsUInt32().GetElement(lane));
        Replace(28, "i32x4.replace_lane", i32, 4, static (a, lane, x) => a.AsUInt32().WithElement(lane, (uint)x).AsByte());
        Extract(29, "i64x2.extract_lane", i64, 2, static (a, lane) => a.AsUInt64().GetElement(lane));
        Replace(30, "i64x2.replace_lane", i64, 2, static (a, lane, x) => a.AsUInt64().WithElement(lane, x).AsByte());

        // Float lanes move as their bits, so a NaN keeps them.
        Extract(31, "f32x4.extract_lane", f32, 4, static (a, lane) => a.AsUInt32().GetElement(lane));
        Replace(32, "f32x4.replace_lane", f32, 4, static (a, lane, x) => a.AsUInt32().WithElement(lane, (uint)x).AsByte());
        Extract(33, "f64x2.extract_lane", f64, 2, static (a, lane) => a.AsUInt64().GetElement(lane));
        Replace(34, "f64x2.replace_lane", f64, 2, static (a, lane, x) => a.AsUInt64().WithElement(lane, x).AsByte());

        // Comparisons.
        Comparisons<sbyte, byte>(35, "i8x16");
        Comparisons<short, ushort>(45, "i16x8");
        Comparisons<int, uint>(55, "i32x4");
        FloatComparisons<float>(65, "f32x4");
        FloatComparisons<double>(71, "f64x2");
        Binary(214, "i64x2.eq", static (a, b) => Vector128.Equals(a.AsInt64(), b.AsInt64()).AsByte());
        Binary(215, "i64x2.ne", static (a, b) => ~Vector128.Equals(a.AsInt64(), b.AsInt64()).AsByte());
        Binary(216, "i64x2.lt_s", static (a, b) => Vector128.LessThan(a.AsInt64(), b.AsInt64()).AsByte());
        Binary(217, "i64x2.gt_s", static (a, b) => Vector128.GreaterThan(a.AsInt64(), b.AsInt64()).AsByte());
        Binary(218, "i64x2.le_s", static (a, b) => Vector128.LessThanOrEqual(a.AsInt64(), b.AsInt64()).AsByte());
        Binary(219, "i64x2.ge_s", static (a, b) => Vector128.GreaterThanOrEqual(a.AsInt64(), b.AsInt64()).AsByte());

        // Bits.
        Unary(77, "v128.not", static a => ~a);
        Binary(78, "v128.and", static (a, b) => a & b);
        Binary(79, "v128.andnot", static (a, b) => Vector128.AndNot(a, b));
        Binary(80, "v128.or", static (a, b) => a | b);
        Binary(81, "v128.xor", static (a, b) => a ^ b);
        Ternary(82, "v128.bitselect", static (a, b, mask) => Vector128.ConditionalSelect(mask, a, b));
        Test(83, "v128.any_true", static a => a == V.Zero ? 0 : 1);

        // Integers. Arithmetic wraps, and a shift count is taken modulo the lane width.
        Integers<sbyte>(96, "i8x16");
        Integers<short>(128, "i16x8");
        Integers<int>(160, "i32x4");
        Integers<long>(192, "i64x2");
        Unary(98, "i8x16.popcnt", static a =>
        {
            a -= (a >>> 1) & Vector128.Create((byte)0x55);
            a = (a & Vector128.Create((byte)0x33)) + ((a >>> 2) & Vector128.Create((byte)0x33));
            return (a + (a >>> 4)) & Vector128.Create((byte)0x0F);
        });
        Shift(107, "i8x16.shl", static (a, n) => a << (n & 7));
        Shift(108, "i8x16.shr_s", static (a, n) => (a.AsSByte() >> (n & 7)).AsByte());
        Shift(109, "i8x16.shr_u", static (a, n) => a >>> (n & 7));
        Shift(139, "i16x8.shl", static (a, n) => (a.AsInt16() << (n & 15)).AsByte());
        Shift(140, "i16x8.shr_s", static (a, n) => (a.AsInt16() >> (n & 15)).AsByte());
        Shift(141, "i16x8.shr_u", static (a, n) => (a.AsInt16() >>> (n & 15)).AsByte());
        Shift(171, "i32x4.shl", static (a, n) => (a.AsInt32() << (n & 31)).AsByte());
        Shift(172, "i32x4.shr_s", static (a, n) => (a.AsInt32() >> (n & 31)).AsByte());
        Shift(173, "i32x4.shr_u", static (a, n) => (a.AsInt32() >>> (n & 31)).AsByte());
        Shift(203, "i64x2.shl", static (a, n) => (a.AsInt64() << (n & 63)).AsByte());
        Shift(204, "i64x2.shr_s", static (a, n) => (a.AsInt64() >> (n & 63)).AsByte());
        Shift(205, "i64x2.shr_u", static (a, n) => (a.AsInt64() >>> (n & 63)).AsByte());
        Saturating<sbyte, byte>(111, "i8x16");
        Saturating<short, ushort>(143, "i16x8");
        MinimumMaximum<sbyte, byte>(118, "i8x16");
        MinimumMaximum<short, ushort>(150, "i16x8");
        MinimumMaximum<int, uint>(182, "i32x4");
        Binary(149, "i16x8.mul", static (a, b) => (a.AsInt16() * b.AsInt16()).AsByte());
        Binary(181, "i32x4.mul", static (a, b) => (a.AsInt32() * b.AsInt32()).AsByte());
        Binary(213, "i64x2.mul", static (a, b) => (a.AsInt64() * b.AsInt64()).AsByte());

        // The average rounded up, without the carry that a sum would lose.
        Binary(123, "i8x16.avgr_u", static (a, b) => (a | b) - ((a ^ b) >>> 1));
        Binary(155, "i16x8.avgr_u", static (a, b) =>
            ((a.AsUInt16() | b.AsUInt16()) - ((a.AsUInt16() ^ b.AsUInt16()) >>> 1)).AsByte());

        // Narrowing reads both as signed and clamps to the narrow type's range.
        Binary(101, "i8x16.narrow_i16x8_s", static (a, b) => Narrow(a.AsInt16(), b.AsInt16(), sbyte.MinValue, sbyte.MaxValue));
        Binary(102, "i8x16.narrow_i16x8_u", static (a, b) => Narrow(a.AsInt16(), b.AsInt16(), byte.MinValue, byte.MaxValue));
        Binary(133, "i16x8.narrow_i32x4_s", static (a, b) => Narrow(a.AsInt32(), b.AsInt32(), short.MinValue, short.MaxValue));
        Binary(134, "i16x8.narrow_i32x4_u", static (a, b) => Narrow(a.AsInt32(), b.AsInt32(), ushort.MinValue, ushort.MaxValue));

        Unary(135, "i16x8.extend_low_i8x16_s", static a => Vector128.WidenLower(a.AsSByte()).AsByte());
        Unary(136, "i16x8.extend_high_i8x16_s", static a => Vector128.WidenUpper(a.AsSByte()).AsByte());
        Unary(137, "i16x8.extend_low_i8x16_u", static a => Vector128.WidenLower(a).AsByte());
        Unary(138, "i16x8.extend_high_i8x16_u", static a => Vector128.WidenUpper(a).AsByte());
        Unary(167, "i32x4.extend_low_i16x8_s", static a => Vector128.WidenLower(a.AsInt16()).AsByte());
        Unary(168, "i32x4.extend_high_i16x8_s", static a => Vector128.WidenUpper(a.AsInt16()).AsByte());
        Unary(169, "i32x4.extend_low_i16x8_u", static a => Vector128.WidenLower(a.AsUInt16()).AsByte());
        Unary(170, "i32x4.extend_high_i16x8_u", static a => Vector128.WidenUpper(a.AsUInt16()).AsByte());
        Unary(199, "i64x2.extend_low_i32x4_s", static a => Vector128.WidenLower(a.AsInt32()).AsByte());
        Unary(200, "i64x2.extend_high_i32x4_s", static a => Vector128.WidenUpper(a.AsInt32()).AsByte());
        Unary(201, "i64x2.extend_low_i32x4_u", static a => Vector128.WidenLower(a.AsUInt32()).AsByte());
        Unary(202, "i64x2.extend_high_i32x4_u", static a => Vector128.WidenUpper(a.AsUInt32()).AsByte());

        // The products of extended lanes cannot overflow, so multiplying in the wide type is exact.
        Binary(156, "i16x8.extmul_low_i8x16_s", static (a, b) =>
            (Vector128.WidenLower(a.AsSByte()) * Vector128.WidenLower(b.AsSByte())).AsByte());
        Binary(157, "i16x8.extmul_high_i8x16_s", static (a, b) =>
            (Vector128.WidenUpper(a.AsSByte()) * Vector128.WidenUpper(b.AsSByte())).AsByte());
        Binary(158, "i16x8.extmul_low_i8x16_u", static (a, b) => (Vector128.WidenLower(a) * Vector128.WidenLower(b)).AsByte());
        Binary(159, "i16x8.extmul_high_i8x16_u", static (a, b) => (Vector128.WidenUpper(a) * Vector128.WidenUpper(b)).AsByte());
        Binary(188, "i32x4.extmul_low_i16x8_s", static (a, b) =>
            (Vector128.WidenLower(a.AsInt16()) * Vector128.WidenLower(b.AsInt16())).AsByte());
        Binary(189, "i32x4.extmul_high_i16x8_s", static (a, b) =>
            (Vector128.WidenUpper(a.AsInt16()) * Vector128.WidenUpper(b.AsInt16())).AsByte());
        Binary(190, "i32x4.extmul_low_i16x8_u", static (a, b) =>
            (Vector128.WidenLower(a.AsUInt16()) * Vector128.WidenLower(b.AsUInt16())).AsByte());
        Binary(191, "i32x4.extmul_high_i16x8_u", static (a, b) =>
            (Vector128.WidenUpper(a.AsUInt16()) * Vector128.WidenUpper(b.AsUInt16())).AsByte());
        Binary(220, "i64x2.extmul_low_i32x4_s", static (a, b) =>
            (Vector128.WidenLower(a.AsInt32()) * Vector128.WidenLower(b.AsInt32())).AsByte());
        Binary(221, "i64x2.extmul_high_i32x4_s", static (a, b) =>
            (Vector128.WidenUpper(a.AsInt32()) * Vector128.WidenUpper(b.AsInt32())).AsByte());
        Binary(222, "i64x2.extmul_low_i32x4_u", static (a, b) =>
            (Vector128.WidenLower(a.AsUInt32()) * Vector128.WidenLower(b.AsUInt32())).AsByte());
        Binary(223, "i64x2.extmul_high_i32x4_u", static (a, b) =>
            (Vector128.WidenUpper(a.AsUInt32()) * Vector128.WidenUpper(b.AsUInt32())).AsByte());

        // Adjacent lanes, taken apart by shifting within the lane twice as wide.
        Unary(124, "i16x8.extadd_pairwise_i8x16_s", static a => (Low(a.AsInt16()) + (a.AsInt16() >> 8)).AsByte());
        Unary(125, "i16x8.extadd_pairwise_i8x16_u", static a =>
            ((a.AsUInt16() & Vector128.Create((ushort)0xFF)) + (a.AsUInt16() >>> 8)).AsByte());
        Unary(126, "i32x4.extadd_pairwise_i16x8_s", static a => (Low(a.AsInt32()) + (a.AsInt32() >> 16)).AsByte());
        Unary(127, "i32x4.extadd_pairwise_i16x8_u", static a =>
            ((a.AsUInt32() & Vector128.Create(0xFFFFu)) + (a.AsUInt32() >>> 16)).AsByte());
        Binary(186, "i32x4.dot_i16x8_s", static (a, b) =>
            ((Low(a.AsInt32()) * Low(b.AsInt32())) + ((a.AsInt32() >> 16) * (b.AsInt32() >> 16))).AsByte());
        Binary(130, "i16x8.q15mulr_sat_s", static (a, b) => Q15(a.AsInt16(), b.AsInt16()));

        // Floats. abs, neg, pmin and pmax move bits and keep a NaN's; the rest make the canonical NaN.
        Floats<float>(224, "f32x4");
        Floats<double>(236, "f64x2");
        Unary(103, "f32x4.ceil", static a => Canonical(Vector128.Ceiling(a.AsSingle())));
        Unary(104, "f32x4.floor", static a => Canonical(Vector128.Floor(a.AsSingle())));
        Unary(105, "f32x4.trunc", static a => Canonical(Vector128.Truncate(a.AsSingle())));
        Unary(106, "f32x4.nearest", static a => Canonical(Vector128.Round(a.AsSingle())));
        Unary(116, "f64x2.ceil", static a => Canonical(Vector128.Ceiling(a.AsDouble())));
        Unary(117, "f64x2.floor", static a => Canonical(Vector128.Floor(a.AsDouble())));
        Unary(122, "f64x2.trunc", static a => Canonical(Vector128.Truncate(a.AsDouble())));
        Unary(148, "f64x2.nearest", static a => Canonical(Vector128.Round(a.AsDouble())));

        // Conversions. .NET's scalar casts round to nearest, saturate and give 0 for NaN, as these ask.
        Unary(94, "f32x4.demote_f64x2_zero", static a =>
        {
            Vector128<double> x = a.AsDouble();
            return Canonical(Vector128.Create((float)x.GetElement(0), (float)x.GetElement(1), 0, 0));
        });
        Unary(95, "f64x2.promote_low_f32x4", static a =>
        {
            Vector128<float> x = a.AsSingle();
            return Canonical(Vector128.Create((double)x.GetElement(0), x.GetElement(1)));
        });
        Func<V, V> truncateSigned = static a => Vector128.ConvertToInt32(a.AsSingle()).AsByte();
        Func<V, V> truncateUnsigned = static a => Vector128.ConvertToUInt32(a.AsSingle()).AsByte();
        Func<V, V> truncateSignedZero = static a =>
        {
            Vector128<double> x = a.AsDouble();
            return Vector128.Create((int)x.GetElement(0), (int)x.GetElement(1), 0, 0).AsByte();
        };
        Func<V, V> truncateUnsignedZero = static a =>
        {
            Vector128<double> x = a.AsDouble();
            return Vector128.Create((uint)x.GetElement(0), (uint)x.GetElement(1), 0, 0).AsByte();
        };
        Unary(248, "i32x4.trunc_sat_f32x4_s", truncateSigned);
        Unary(249, "i32x4.trunc_sat_f32x4_u", truncateUnsigned);
        Unary(250, "f32x4.convert_i32x4_s", static a => Vector128.ConvertToSingle(a.AsInt32()).AsByte());
        Unary(251, "f32x4.convert_i32x4_u", static a =>
        {
            Vector128<uint> x = a.AsUInt32();
            return Vector128.Create((float)x.GetElement(0), (float)x.GetElement(1), (float)x.GetElement(2), (float)x.GetElement(3))
                .AsByte();
        });
        Unary(252, "i32x4.trunc_sat_f64x2_s_zero", truncateSignedZero);
        Unary(253, "i32x4.trunc_sat_f64x2_u_zero", truncateUnsignedZero);
        Unary(254, "f64x2.convert_low_i32x4_s", static a =>
        {
            Vector128<int> x = a.AsInt32();
            return Vector128.Create((double)x.GetElement(0), x.GetElement(1)).AsByte();
        });
        Unary(255, "f64x2.convert_low_i32x4_u", static a =>
        {
            Vector128<uint> x = a.AsUInt32();
            return Vector128.Create((double)x.GetElement(0), x.GetElement(1)).AsByte();
        });

        // Relaxed instructions (specification section "Relaxed Operations"): swizzle gives 0 past the end,
        // truncation saturates, multiply-add is not fused, lane selection is bitwise, minimum and maximum are
        // the ordinary ones, and both dot products and the Q15 product saturate with signed operands.
        Binary(256, "i8x16.relaxed_swizzle", static (a, b) => Vector128.Shuffle(a, b));
        Unary(257, "i32x4.relaxed_trunc_f32x4_s", truncateSigned);
        Unary(258, "i32x4.relaxed_trunc_f32x4_u", truncateUnsigned);
        Unary(259, "i32x4.relaxed_trunc_f64x2_s_zero", truncateSignedZero);
        Unary(260, "i32x4.relaxed_trunc_f64x2_u_zero", truncateUnsignedZero);
        MultiplyAdds<float>(261, "f32x4");
        MultiplyAdds<double>(263, "f64x2");
        for (int i = 0; i < 4; i++)
        {
            Ternary(265 + i, $"i{8 << i}x{16 >> i}.relaxed_laneselect", static (a, b, mask) =>
                Vector128.ConditionalSelect(mask, a, b));
        }

        Binary(269, "f32x4.relaxed_min", static (a, b) => Canonical(Vector128.Min(a.AsSingle(), b.AsSingle())));
        Binary(270, "f32x4.relaxed_max", static (a, b) => Canonical(Vector128.Max(a.AsSingle(), b.AsSingle())));
        Binary(271, "f64x2.relaxed_min", static (a, b) => Canonical(Vector128.Min(a.AsDouble(), b.AsDouble())));
        Binary(272, "f64x2.relaxed_max", static (a, b) => Canonical(Vector128.Max(a.AsDouble(), b.AsDouble())));
        Binary(273, "i16x8.relaxed_q15mulr_s", static (a, b) => Q15(a.AsInt16(), b.AsInt16()));
        Binary(274, "i16x8.relaxed_dot_i8x16_i7x16_s", static (a, b) => RelaxedDot(a, b));
        Ternary(275, "i32x4.relaxed_dot_i8x16_i7x16_add_s", static (a, b, c) =>
        {
            Vector128<int> pairs = RelaxedDot(a, b).AsInt32();
            return (Low(pairs) + (pairs >> 16) + c.AsInt32()).AsByte();
        });

        return table;

        void Comparisons<TSigned, TUnsigned>(int code, string shape)
        {
            Binary(code, $"{shape}.eq", static (a, b) => Vector128.Equals(a.As<byte, TSigned>(), b.As<byte, TSigned>()).As<TSigned, byte>());
            Binary(code + 1, $"{shape}.ne", static (a, b) => ~Vector128.Equals(a.As<byte, TSigned>(), b.As<byte, TSigned>()).As<TSigned, byte>());
            Binary(code + 2, $"{shape}.lt_s", static (a, b) => Vector128.LessThan(a.As<byte, TSigned>(), b.As<byte, TSigned>()).As<TSigned, byte>());
            Binary(code + 3, $"{shape}.lt_u", static (a, b) => Vector128.LessThan(a.As<byte, TUnsigned>(), b.As<byte, TUnsigned>()).As<TUnsigned, byte>());
            Binary(code + 4, $"{shape}.gt_s", static (a, b) => Vector128.GreaterThan(a.As<byte, TSigned>(), b.As<byte, TSigned>()).As<TSigned, byte>());
            Binary(code + 5, $"{shape}.gt_u", static (a, b) => Vector128.GreaterThan(a.As<byte, TUnsigned>(), b.As<byte, TUnsigned>()).As<TUnsigned, byte>());
            Binary(code + 6, $"{shape}.le_s", static (a, b) => Vector128.LessThanOrEqual(a.As<byte, TSigned>(), b.As<byte, TSigned>()).As<TSigned, byte>());
            Binary(code + 7, $"{shape}.le_u", static (a, b) => Vector128.LessThanOrEqual(a.As<byte, TUnsigned>(), b.As<byte, TUnsigned>()).As<TUnsigned, byte>());
            Binary(code + 8, $"{shape}.ge_s", static (a, b) => Vector128.GreaterThanOrEqual(a.As<byte, TSigned>(), b.As<byte, TSigned>()).As<TSigned, byte>());
            Binary(code + 9, $"{shape}.ge_u", static (a, b) => Vector128.GreaterThanOrEqual(a.As<byte, TUnsigned>(), b.As<byte, TUnsigned>()).As<TUnsigned, byte>());
        }

        void FloatComparisons<T>(int code, string shape)
        {
            Binary(code, $"{shape}.eq", static (a, b) => Vector128.Equals(a.As<byte, T>(), b.As<byte, T>()).As<T, byte>());
            Binary(code + 1, $"{shape}.ne", static (a, b) => ~Vector128.Equals(a.As<byte, T>(), b.As<byte, T>()).As<T, byte>());
            Binary(code + 2, $"{shape}.lt", static (a, b) => Vector128.LessThan(a.As<byte, T>(), b.As<byte, T>()).As<T, byte>());
            Binary(code + 3, $"{shape}.gt", static (a, b) => Vector128.GreaterThan(a.As<byte, T>(), b.As<byte, T>()).As<T, byte>());
            Binary(code + 4, $"{shape}.le", static (a, b) => Vector128.LessThanOrEqual(a.As<byte, T>(), b.As<byte, T>()).As<T, byte>());
            Binary(code + 5, $"{shape}.ge", static (a, b) => Vector128.GreaterThanOrEqual(a.As<byte, T>(), b.As<byte, T>()).As<T, byte>());
        }

        // abs, neg, all_true, bitmask, add and sub sit at the same places in each block of integer codes.
        void Integers<T>(int code, string shape)
            where T : IBinaryInteger<T>, ISignedNumber<T>
        {
            // Not Vector128.Abs, which may refuse the smallest number; here it stays itself.
            Unary(code, $"{shape}.abs", static a =>
            {
                Vector128<T> x = a.As<byte, T>();
                return Vector128.ConditionalSelect(Vector128.LessThan(x, Vector128<T>.Zero), -x, x).As<T, byte>();
            });
            Unary(code + 1, $"{shape}.neg", static a => (-a.As<byte, T>()).As<T, byte>());
            Test(code + 3, $"{shape}.all_true", static a => Vector128.EqualsAny(a.As<byte, T>(), Vector128<T>.Zero) ? 0 : 1);
            Test(code + 4, $"{shape}.bitmask", static a => (int)a.As<byte, T>().ExtractMostSignificantBits());
            int add = code == 96 ? 110 : code + 14;
            Binary(add, $"{shape}.add", static (a, b) => (a.As<byte, T>() + b.As<byte, T>()).As<T, byte>());
            Binary(add + 3, $"{shape}.sub", static (a, b) => (a.As<byte, T>() - b.As<byte, T>()).As<T, byte>());
        }

        void Saturating<TSigned, TUnsigned>(int code, string shape)
        {
            Binary(code, $"{shape}.add_sat_s", static (a, b) => Vector128.AddSaturate(a.As<byte, TSigned>(), b.As<byte, TSigned>()).As<TSigned, byte>());
            Binary(code + 1, $"{shape}.add_sat_u", static (a, b) => Vector128.AddSaturate(a.As<byte, TUnsigned>(), b.As<byte, TUnsigned>()).As<TUnsigned, byte>());
            Binary(code + 3, $"{shape}.sub_sat_s", static (a, b) => Vector128.SubtractSaturate(a.As<byte, TSigned>(), b.As<byte, TSigned>()).As<TSigned, byte>());
            Binary(code + 4, $"{shape}.sub_sat_u", static (a, b) => Vector128.SubtractSaturate(a.As<byte, TUnsigned>(), b.As<byte, TUnsigned>()).As<TUnsigned, byte>());
        }

        void MinimumMaximum<TSigned, TUnsigned>(int code, string shape)
        {
            Binary(code, $"{shape}.min_s", static (a, b) => Vector128.Min(a.As<byte, TSigned>(), b.As<byte, TSigned>()).As<TSigned, byte>());
            Binary(code + 1, $"{shape}.min_u", static (a, b) => Vector128.Min(a.As<byte, TUnsigned>(), b.As<byte, TUnsigned>()).As<TUnsigned, byte>());
            Binary(code + 2, $"{shape}.max_s", static (a, b) => Vector128.Max(a.As<byte, TSigned>(), b.As<byte, TSigned>()).As<TSigned, byte>());
            Binary(code + 3, $"{shape}.max_u", static (a, b) => Vector128.Max(a.As<byte, TUnsigned>(), b.As<byte, TUnsigned>()).As<TUnsigned, byte>());
        }

        void Floats<T>(int code, string shape)
            where T : IBinaryFloatingPointIeee754<T>
        {
            Unary(code, $"{shape}.abs", static a => Vector128.AndNot(a.As<byte, T>(), Vector128.Create(T.NegativeZero)).As<T, byte>());
            Unary(code + 1, $"{shape}.neg", static a => (a.As<byte, T>() ^ Vector128.Create(T.NegativeZero)).As<T, byte>());
            Unary(code + 3, $"{shape}.sqrt", static a => Canonical(Vector128.Sqrt(a.As<byte, T>())));
            Binary(code + 4, $"{shape}.add", static (a, b) => Canonical(a.As<byte, T>() + b.As<byte, T>()));
            Binary(code + 5, $"{shape}.sub", static (a, b) => Canonical(a.As<byte, T>() - b.As<byte, T>()));
            Binary(code + 6, $"{shape}.mul", static (a, b) => Canonical(a.As<byte, T>() * b.As<byte, T>()));
            Binary(code + 7, $"{shape}.div", static (a, b) => Canonical(a.As<byte, T>() / b.As<byte, T>()));

            // Minimum and maximum pass a NaN on and order -0 below 0.
            Binary(code + 8, $"{shape}.min", static (a, b) => Canonical(Vector128.Min(a.As<byte, T>(), b.As<byte, T>())));
            Binary(code + 9, $"{shape}.max", static (a, b) => Canonical(Vector128.Max(a.As<byte, T>(), b.As<byte, T>())));
            Binary(code + 10, $"{shape}.pmin", static (a, b) =>
                Vector128.ConditionalSelect(Vector128.LessThan(b.As<byte, T>(), a.As<byte, T>()), b.As<byte, T>(), a.As<byte, T>())
                    .As<T, byte>());
            Binary(code + 11, $"{shape}.pmax", static (a, b) =>
                Vector128.ConditionalSelect(Vector128.LessThan(a.As<byte, T>(), b.As<byte, T>()), b.As<byte, T>(), a.As<byte, T>())
                    .As<T, byte>());
        }

        void MultiplyAdds<T>(int code, string shape)
            where T : IBinaryFloatingPointIeee754<T>
        {
            Ternary(code, $"{shape}.relaxed_madd", static (a, b, c) =>
                Canonical((a.As<byte, T>() * b.As<byte, T>()) + c.As<byte, T>()));
            Ternary(code + 1, $"{shape}.relaxed_nmadd", static (a, b, c) =>
                Canonical(((a.As<byte, T>() ^ Vector128.Create(T.NegativeZero)) * b.As<byte, T>()) + c.As<byte, T>()));
        }
    }

    // Every NaN lane becomes the positive canonical one. (.NET's own NaN constant has the sign bit set.)
    private static V Canonical<T>(Vector128<T> value)
    {
        V nan = typeof(T) == typeof(float)
            ? Vector128.Create(0x7FC0_0000u).AsByte()
            : Vector128.Create(0x7FF8_0000_0000_0000UL).AsByte();
        return Vector128.ConditionalSelect(Vector128.Equals(value, value).As<T, byte>(), value.As<T, byte>(), nan);
    }

    // The low half of each lane, sign-extended.
    private static Vector128<short> Low(Vector128<short> value) => (value << 8) >> 8;

    private static Vector128<int> Low(Vector128<int> value) => (value << 16) >> 16;

    private static V Narrow(Vector128<short> low, Vector128<short> high, int minimum, int maximum)
    {
        Vector128<short> min = Vector128.Create((short)minimum);
        Vector128<short> max = Vector128.Create((short)maximum);
        return Vector128.Narrow(Vector128.Min(Vector128.Max(low, min), max), Vector128.Min(Vector128.Max(high, min), max))
            .AsByte();
    }

    private static V Narrow(Vector128<int> low, Vector128<int> high, int minimum, int maximum)
    {
        Vector128<int> min = Vector128.Create(minimum);
        Vector128<int> max = Vector128.Create(maximum);
        return Vector128.Narrow(Vector128.Min(Vector128.Max(low, min), max), Vector128.Min(Vector128.Max(high, min), max))
            .AsByte();
    }

    // (a * b + 0x4000) >> 15, saturated: only the square of the smallest number is out of range.
    private static V Q15(Vector128<short> a, Vector128<short> b)
    {
        Vector128<int> half = Vector128.Create(0x4000);
        Vector128<int> low = ((Vector128.WidenLower(a) * Vector128.WidenLower(b)) + half) >> 15;
        Vector128<int> high = ((Vector128.WidenUpper(a) * Vector128.WidenUpper(b)) + half) >> 15;
        return Narrow(low, high, short.MinValue, short.MaxValue);
    }

    private static V RelaxedDot(V a, V b) => Vector128.AddSaturate(
        Low(a.AsInt16()) * Low(b.AsInt16()), (a.AsInt16() >> 8) * (b.AsInt16() >> 8)).AsByte();
}

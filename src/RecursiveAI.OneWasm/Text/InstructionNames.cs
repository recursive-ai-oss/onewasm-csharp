using System.Collections.Frozen;
using RecursiveAI.OneWasm.Binary;

namespace RecursiveAI.OneWasm.Text;

/// <summary>What follows an instruction's name.</summary>
internal enum Immediate
{
    None,
    Structured,
    Label,
    LabelTable,
    Function,
    CallIndirect,
    Select,
    Local,
    Global,
    Table,
    TableCopy,
    TableInit,
    Element,
    MemoryArgument,
    Memory,
    MemoryCopy,
    MemoryInit,
    Data,
    I32,
    I64,
    F32,
    F64,
    V128,
    Shuffle,
    Lane,
    MemoryLane,
    HeapType,
    CastType,
    BranchOnCast,
    Type,
    TypeField,
    ArrayFixed,
    TypeData,
    TypeElement,
    TypeType,
    Tag,
}

/// <param name="Code">As in <see cref="Opcode"/>.</param>
/// <param name="Immediate">What follows the name.</param>
/// <param name="Align">For memory accesses, the natural alignment as a power of two.</param>
internal readonly record struct Instruction(Opcode Code, Immediate Immediate, int Align = 0);

/// <summary>
/// The instruction names of the text format with their binary codes, over all of release 3.0. Codes the
/// engine does not run yet have no <see cref="Opcode"/> member.
/// </summary>
internal static class InstructionNames
{
    private const int Gc = 0xFB0000;
    private const int Misc = 0xFC0000;
    private const int Vector = 0xFD0000;

    public static readonly FrozenDictionary<string, Instruction> ByName = Build();

    private static FrozenDictionary<string, Instruction> Build()
    {
        var all = new Dictionary<string, Instruction>(StringComparer.Ordinal);

        // Names with consecutive codes; "-" leaves a code unused.
        void Run(int code, string names, Immediate immediate = Immediate.None, int align = 0)
        {
            foreach (string name in names.Split(' '))
            {
                if (name != "-")
                {
                    all.Add(name, new Instruction((Opcode)code, immediate, align));
                }

                code++;
            }
        }

        // The same operations for several shapes.
        void Shaped(int code, string shape, string names) =>
            Run(code, string.Join(' ', names.Split(' ').Select(n => n == "-" ? n : $"{shape}.{n}")));

        Run(0x00, "unreachable nop");
        Run(0x02, "block loop if else", Immediate.Structured);
        Run(0x06, "try catch", Immediate.Structured);
        Run(0x08, "throw", Immediate.Tag);
        Run(0x09, "rethrow", Immediate.Label);
        Run(0x18, "delegate catch_all", Immediate.Structured);
        Run(0x0A, "throw_ref end");
        all["end"] = new Instruction(Opcode.End, Immediate.Structured);
        Run(0x0C, "br br_if", Immediate.Label);
        Run(0x0E, "br_table", Immediate.LabelTable);
        Run(0x0F, "return");
        Run(0x10, "call", Immediate.Function);
        Run(0x11, "call_indirect", Immediate.CallIndirect);
        Run(0x12, "return_call", Immediate.Function);
        Run(0x13, "return_call_indirect", Immediate.CallIndirect);
        Run(0x14, "call_ref return_call_ref", Immediate.Type);
        Run(0x1A, "drop");
        Run(0x1B, "select", Immediate.Select);
        Run(0x1F, "try_table", Immediate.Structured);
        Run(0x20, "local.get local.set local.tee", Immediate.Local);
        Run(0x23, "global.get global.set", Immediate.Global);
        Run(0x25, "table.get table.set", Immediate.Table);

        (string Names, int Align)[] accesses =
        [
            ("i32.load", 2), ("i64.load", 3), ("f32.load", 2), ("f64.load", 3), ("i32.load8_s", 0), ("i32.load8_u", 0),
            ("i32.load16_s", 1), ("i32.load16_u", 1), ("i64.load8_s", 0), ("i64.load8_u", 0), ("i64.load16_s", 1),
            ("i64.load16_u", 1), ("i64.load32_s", 2), ("i64.load32_u", 2), ("i32.store", 2), ("i64.store", 3),
            ("f32.store", 2), ("f64.store", 3), ("i32.store8", 0), ("i32.store16", 1), ("i64.store8", 0),
            ("i64.store16", 1), ("i64.store32", 2),
        ];
        for (int i = 0; i < accesses.Length; i++)
        {
            Run(0x28 + i, accesses[i].Names, Immediate.MemoryArgument, accesses[i].Align);
        }

        Run(0x3F, "memory.size memory.grow", Immediate.Memory);
        Run(0x41, "i32.const", Immediate.I32);
        Run(0x42, "i64.const", Immediate.I64);
        Run(0x43, "f32.const", Immediate.F32);
        Run(0x44, "f64.const", Immediate.F64);
        Shaped(0x45, "i32", "eqz eq ne lt_s lt_u gt_s gt_u le_s le_u ge_s ge_u");
        Shaped(0x50, "i64", "eqz eq ne lt_s lt_u gt_s gt_u le_s le_u ge_s ge_u");
        Shaped(0x5B, "f32", "eq ne lt gt le ge");
        Shaped(0x61, "f64", "eq ne lt gt le ge");
        const string IntegerOps = "clz ctz popcnt add sub mul div_s div_u rem_s rem_u and or xor shl shr_s shr_u rotl rotr";
        Shaped(0x67, "i32", IntegerOps);
        Shaped(0x79, "i64", IntegerOps);
        const string FloatOps = "abs neg ceil floor trunc nearest sqrt add sub mul div min max copysign";
        Shaped(0x8B, "f32", FloatOps);
        Shaped(0x99, "f64", FloatOps);
        Run(0xA7, "i32.wrap_i64 i32.trunc_f32_s i32.trunc_f32_u i32.trunc_f64_s i32.trunc_f64_u");
        Run(0xAC, "i64.extend_i32_s i64.extend_i32_u i64.trunc_f32_s i64.trunc_f32_u i64.trunc_f64_s i64.trunc_f64_u");
        Run(0xB2, "f32.convert_i32_s f32.convert_i32_u f32.convert_i64_s f32.convert_i64_u f32.demote_f64");
        Run(0xB7, "f64.convert_i32_s f64.convert_i32_u f64.convert_i64_s f64.convert_i64_u f64.promote_f32");
        Run(0xBC, "i32.reinterpret_f32 i64.reinterpret_f64 f32.reinterpret_i32 f64.reinterpret_i64");
        Run(0xC0, "i32.extend8_s i32.extend16_s i64.extend8_s i64.extend16_s i64.extend32_s");
        Run(0xD0, "ref.null", Immediate.HeapType);
        Run(0xD1, "ref.is_null");
        Run(0xD2, "ref.func", Immediate.Function);
        Run(0xD3, "ref.eq ref.as_non_null");
        Run(0xD5, "br_on_null br_on_non_null", Immediate.Label);

        Run(Gc + 0, "struct.new struct.new_default", Immediate.Type);
        Run(Gc + 2, "struct.get struct.get_s struct.get_u struct.set", Immediate.TypeField);
        Run(Gc + 6, "array.new array.new_default", Immediate.Type);
        Run(Gc + 8, "array.new_fixed", Immediate.ArrayFixed);
        Run(Gc + 9, "array.new_data", Immediate.TypeData);
        Run(Gc + 10, "array.new_elem", Immediate.TypeElement);
        Run(Gc + 11, "array.get array.get_s array.get_u array.set", Immediate.Type);
        Run(Gc + 15, "array.len");
        Run(Gc + 16, "array.fill", Immediate.Type);
        Run(Gc + 17, "array.copy", Immediate.TypeType);
        Run(Gc + 18, "array.init_data", Immediate.TypeData);
        Run(Gc + 19, "array.init_elem", Immediate.TypeElement);

        // The nullable forms of these two have the code one higher.
        Run(Gc + 20, "ref.test", Immediate.CastType);
        Run(Gc + 22, "ref.cast", Immediate.CastType);
        Run(Gc + 24, "br_on_cast br_on_cast_fail", Immediate.BranchOnCast);
        Run(Gc + 26, "any.convert_extern extern.convert_any ref.i31 i31.get_s i31.get_u");

        Run(Misc + 0, "i32.trunc_sat_f32_s i32.trunc_sat_f32_u i32.trunc_sat_f64_s i32.trunc_sat_f64_u");
        Run(Misc + 4, "i64.trunc_sat_f32_s i64.trunc_sat_f32_u i64.trunc_sat_f64_s i64.trunc_sat_f64_u");
        Run(Misc + 8, "memory.init", Immediate.MemoryInit);
        Run(Misc + 9, "data.drop", Immediate.Data);
        Run(Misc + 10, "memory.copy", Immediate.MemoryCopy);
        Run(Misc + 11, "memory.fill", Immediate.Memory);
        Run(Misc + 12, "table.init", Immediate.TableInit);
        Run(Misc + 13, "elem.drop", Immediate.Element);
        Run(Misc + 14, "table.copy", Immediate.TableCopy);
        Run(Misc + 15, "table.grow table.size table.fill", Immediate.Table);

        BuildVector(Run, Shaped);
        return all.ToFrozenDictionary(StringComparer.Ordinal);
    }

    private static void BuildVector(Action<int, string, Immediate, int> run, Action<int, string, string> shaped)
    {
        const Immediate Access = Immediate.MemoryArgument;
        run(Vector + 0, "v128.load", Access, 4);
        run(Vector + 1, "v128.load8x8_s v128.load8x8_u v128.load16x4_s v128.load16x4_u v128.load32x2_s v128.load32x2_u", Access, 3);
        run(Vector + 7, "v128.load8_splat", Access, 0);
        run(Vector + 8, "v128.load16_splat", Access, 1);
        run(Vector + 9, "v128.load32_splat", Access, 2);
        run(Vector + 10, "v128.load64_splat", Access, 3);
        run(Vector + 11, "v128.store", Access, 4);
        run(Vector + 12, "v128.const", Immediate.V128, 0);
        run(Vector + 13, "i8x16.shuffle", Immediate.Shuffle, 0);
        run(Vector + 14, "i8x16.swizzle i8x16.splat i16x8.splat i32x4.splat i64x2.splat f32x4.splat f64x2.splat", Immediate.None, 0);
        run(Vector + 21, "i8x16.extract_lane_s i8x16.extract_lane_u i8x16.replace_lane i16x8.extract_lane_s", Immediate.Lane, 0);
        run(Vector + 25, "i16x8.extract_lane_u i16x8.replace_lane i32x4.extract_lane i32x4.replace_lane", Immediate.Lane, 0);
        run(Vector + 29, "i64x2.extract_lane i64x2.replace_lane f32x4.extract_lane f32x4.replace_lane", Immediate.Lane, 0);
        run(Vector + 33, "f64x2.extract_lane f64x2.replace_lane", Immediate.Lane, 0);
        const string Comparisons = "eq ne lt_s lt_u gt_s gt_u le_s le_u ge_s ge_u";
        shaped(Vector + 35, "i8x16", Comparisons);
        shaped(Vector + 45, "i16x8", Comparisons);
        shaped(Vector + 55, "i32x4", Comparisons);
        shaped(Vector + 65, "f32x4", "eq ne lt gt le ge");
        shaped(Vector + 71, "f64x2", "eq ne lt gt le ge");
        shaped(Vector + 77, "v128", "not and andnot or xor bitselect any_true");
        run(Vector + 84, "v128.load8_lane", Immediate.MemoryLane, 0);
        run(Vector + 85, "v128.load16_lane", Immediate.MemoryLane, 1);
        run(Vector + 86, "v128.load32_lane", Immediate.MemoryLane, 2);
        run(Vector + 87, "v128.load64_lane", Immediate.MemoryLane, 3);
        run(Vector + 88, "v128.store8_lane", Immediate.MemoryLane, 0);
        run(Vector + 89, "v128.store16_lane", Immediate.MemoryLane, 1);
        run(Vector + 90, "v128.store32_lane", Immediate.MemoryLane, 2);
        run(Vector + 91, "v128.store64_lane", Immediate.MemoryLane, 3);
        run(Vector + 92, "v128.load32_zero", Access, 2);
        run(Vector + 93, "v128.load64_zero", Access, 3);
        run(Vector + 94, "f32x4.demote_f64x2_zero f64x2.promote_low_f32x4", Immediate.None, 0);

        shaped(Vector + 96, "i8x16", "abs neg popcnt all_true bitmask narrow_i16x8_s narrow_i16x8_u");
        shaped(Vector + 103, "f32x4", "ceil floor trunc nearest");
        shaped(Vector + 107, "i8x16", "shl shr_s shr_u add add_sat_s add_sat_u sub sub_sat_s sub_sat_u");
        shaped(Vector + 116, "f64x2", "ceil floor");
        shaped(Vector + 118, "i8x16", "min_s min_u max_s max_u");
        shaped(Vector + 122, "f64x2", "trunc");
        shaped(Vector + 123, "i8x16", "avgr_u");
        shaped(Vector + 124, "i16x8", "extadd_pairwise_i8x16_s extadd_pairwise_i8x16_u");
        shaped(Vector + 126, "i32x4", "extadd_pairwise_i16x8_s extadd_pairwise_i16x8_u");
        shaped(Vector + 128, "i16x8", "abs neg q15mulr_sat_s all_true bitmask narrow_i32x4_s narrow_i32x4_u "
            + "extend_low_i8x16_s extend_high_i8x16_s extend_low_i8x16_u extend_high_i8x16_u shl shr_s shr_u "
            + "add add_sat_s add_sat_u sub sub_sat_s sub_sat_u");
        shaped(Vector + 148, "f64x2", "nearest");
        shaped(Vector + 149, "i16x8", "mul min_s min_u max_s max_u - avgr_u "
            + "extmul_low_i8x16_s extmul_high_i8x16_s extmul_low_i8x16_u extmul_high_i8x16_u");
        shaped(Vector + 160, "i32x4", "abs neg - all_true bitmask - - "
            + "extend_low_i16x8_s extend_high_i16x8_s extend_low_i16x8_u extend_high_i16x8_u shl shr_s shr_u add - - "
            + "sub - - - mul min_s min_u max_s max_u dot_i16x8_s - "
            + "extmul_low_i16x8_s extmul_high_i16x8_s extmul_low_i16x8_u extmul_high_i16x8_u");
        shaped(Vector + 192, "i64x2", "abs neg - all_true bitmask - - "
            + "extend_low_i32x4_s extend_high_i32x4_s extend_low_i32x4_u extend_high_i32x4_u shl shr_s shr_u add - - "
            + "sub - - - mul eq ne lt_s gt_s le_s ge_s "
            + "extmul_low_i32x4_s extmul_high_i32x4_s extmul_low_i32x4_u extmul_high_i32x4_u");
        shaped(Vector + 224, "f32x4", "abs neg - sqrt add sub mul div min max pmin pmax");
        shaped(Vector + 236, "f64x2", "abs neg - sqrt add sub mul div min max pmin pmax");
        run(Vector + 248, "i32x4.trunc_sat_f32x4_s i32x4.trunc_sat_f32x4_u f32x4.convert_i32x4_s f32x4.convert_i32x4_u", Immediate.None, 0);
        run(Vector + 252, "i32x4.trunc_sat_f64x2_s_zero i32x4.trunc_sat_f64x2_u_zero", Immediate.None, 0);
        run(Vector + 254, "f64x2.convert_low_i32x4_s f64x2.convert_low_i32x4_u", Immediate.None, 0);

        // Relaxed operations.
        run(Vector + 256, "i8x16.relaxed_swizzle i32x4.relaxed_trunc_f32x4_s i32x4.relaxed_trunc_f32x4_u", Immediate.None, 0);
        run(Vector + 259, "i32x4.relaxed_trunc_f64x2_s_zero i32x4.relaxed_trunc_f64x2_u_zero", Immediate.None, 0);
        run(Vector + 261, "f32x4.relaxed_madd f32x4.relaxed_nmadd f64x2.relaxed_madd f64x2.relaxed_nmadd", Immediate.None, 0);
        run(Vector + 265, "i8x16.relaxed_laneselect i16x8.relaxed_laneselect i32x4.relaxed_laneselect", Immediate.None, 0);
        run(Vector + 268, "i64x2.relaxed_laneselect f32x4.relaxed_min f32x4.relaxed_max f64x2.relaxed_min", Immediate.None, 0);
        run(Vector + 272, "f64x2.relaxed_max i16x8.relaxed_q15mulr_s i16x8.relaxed_dot_i8x16_i7x16_s", Immediate.None, 0);
        run(Vector + 275, "i32x4.relaxed_dot_i8x16_i7x16_add_s", Immediate.None, 0);
    }
}

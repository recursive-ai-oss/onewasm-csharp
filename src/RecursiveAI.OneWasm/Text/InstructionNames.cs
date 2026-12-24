using System.Collections.Frozen;
using System.Numerics;
using RecursiveAI.OneWasm.Binary;
using RecursiveAI.OneWasm.Vectors;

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

    /// <summary>Nothing in text, a zero byte in binary.</summary>
    ZeroByte,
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
    private const int Atomics = (int)Opcode.Atomic;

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

        Run(Atomics + AtomicCodes.Notify, "memory.atomic.notify memory.atomic.wait32", Immediate.MemoryArgument, 2);
        Run(Atomics + AtomicCodes.Wait64, "memory.atomic.wait64", Immediate.MemoryArgument, 3);
        Run(Atomics + AtomicCodes.Fence, "atomic.fence", Immediate.ZeroByte);

        // The accesses: the kinds in the order of their codes, each in the same seven shapes.
        string[] kinds = ["load", "store", "add", "sub", "and", "or", "xor", "xchg", "cmpxchg"];
        (string Type, string Bits)[] shapes =
            [("i32", ""), ("i64", ""), ("i32", "8"), ("i32", "16"), ("i64", "8"), ("i64", "16"), ("i64", "32")];
        for (int kind = 0, code = AtomicCodes.FirstAccess; kind < kinds.Length; kind++)
        {
            foreach ((string type, string bits) in shapes)
            {
                string unsigned = bits.Length == 0 ? "" : "_u";
                string name = kind switch
                {
                    0 => $"{type}.atomic.load{bits}{unsigned}",
                    1 => $"{type}.atomic.store{bits}",
                    _ => $"{type}.atomic.rmw{bits}.{kinds[kind]}{unsigned}",
                };
                Run(Atomics + code, name, Immediate.MemoryArgument, BitOperations.Log2((uint)AtomicCodes.Width(code)));
                code++;
            }
        }

        foreach (VectorInstruction vector in VectorTable.All)
        {
            Immediate immediate = vector.Shape switch
            {
                VectorShape.Load or VectorShape.Store => Immediate.MemoryArgument,
                VectorShape.LoadLane or VectorShape.StoreLane => Immediate.MemoryLane,
                VectorShape.Const => Immediate.V128,
                VectorShape.Shuffle => Immediate.Shuffle,
                VectorShape.Extract or VectorShape.Replace => Immediate.Lane,
                _ => Immediate.None,
            };
            all.Add(vector.Name, new Instruction(Opcode.Vector + vector.Code, immediate, vector.Align));
        }

        return all.ToFrozenDictionary(StringComparer.Ordinal);
    }
}

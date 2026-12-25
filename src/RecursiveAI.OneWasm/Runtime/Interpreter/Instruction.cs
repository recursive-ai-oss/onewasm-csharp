namespace RecursiveAI.OneWasm.Runtime.Interpreter;

/// <summary>
/// One instruction of the interpreter's own form. <see cref="A"/>, <see cref="B"/> and <see cref="C"/> are
/// slots (offsets in the frame), indexes, immediates or jump targets, as the operation says.
/// </summary>
internal struct Instruction
{
    public Op Op;
    public int A;
    public int B;
    public int C;
}

/// <summary>A translated function, shared by every instance of its module.</summary>
internal sealed class FunctionCode
{
    public required Instruction[] Instructions { get; init; }

    /// <summary>The most slots the function uses.</summary>
    public required int FrameSlots { get; init; }

    public required int ParameterSlots { get; init; }

    /// <summary>The first slot after the locals.</summary>
    public required int LocalsEnd { get; init; }

    public required bool HasReferenceLocals { get; init; }

    /// <summary>The work of a call: a unit, and more for many locals, parameters and results.</summary>
    public required long CallUnits { get; init; }

    /// <summary>How often translating it polled, which every store that uses it does again.</summary>
    public int Polls { get; set; }

    /// <summary>Its index in the module's function index space.</summary>
    public required int FunctionIndex { get; init; }

    /// <summary>The first instruction of each loop, in the order the decoder reports the loops.</summary>
    public required int[] LoopStarts { get; init; }

    public Compiled.Tiering Tiering { get; } = new();

    /// <summary>
    /// Whether calls are many among the instructions, for the compiler, which works it out once: 0 until then, 1
    /// for yes, -1 for no.
    /// </summary>
    public sbyte CallsOften { get; set; }

    public long HandlerBytes { get; init; }

    public long Bytes => 64 + (Instructions.LongLength * 16) + (LoopStarts.Length * 4L) + HandlerBytes;
}

/// <summary>
/// The operations. A is the destination unless said otherwise. The order matters: everything up to
/// <see cref="LastProducer"/> only writes slot A (so the translator may redirect it), and the four groups of
/// <c>i32</c> comparisons list them in the order of the binary format.
/// </summary>
internal enum Op
{
    /// <summary>B and C are the low and high half of the value.</summary>
    Const,

    /// <summary>A = B.</summary>
    Copy,

    // A = B op C.
    I32Add, I32Sub, I32Mul, I32DivS, I32DivU, I32RemS, I32RemU, I32And, I32Or, I32Xor, I32Shl, I32ShrS, I32ShrU, I32Rotl, I32Rotr,
    I64Add, I64Sub, I64Mul, I64DivS, I64DivU, I64RemS, I64RemU, I64And, I64Or, I64Xor, I64Shl, I64ShrS, I64ShrU, I64Rotl, I64Rotr,
    I64Eq, I64Ne, I64LtS, I64LtU, I64GtS, I64GtU, I64LeS, I64LeU, I64GeS, I64GeU,
    F32Eq, F32Ne, F32Lt, F32Gt, F32Le, F32Ge,
    F64Eq, F64Ne, F64Lt, F64Gt, F64Le, F64Ge,
    F32Add, F32Sub, F32Mul, F32Div, F32Min, F32Max, F32Copysign,
    F64Add, F64Sub, F64Mul, F64Div, F64Min, F64Max, F64Copysign,

    // A = B op the constant C (sign-extended for i64).
    I32AddImm, I32SubImm, I32MulImm, I32AndImm, I32OrImm, I32XorImm, I32ShlImm, I32ShrSImm, I32ShrUImm,
    I64AddImm, I64SubImm, I64MulImm, I64AndImm, I64OrImm, I64XorImm, I64ShlImm, I64ShrSImm, I64ShrUImm,

    I32Eq, I32Ne, I32LtS, I32LtU, I32GtS, I32GtU, I32LeS, I32LeU, I32GeS, I32GeU,
    I32EqImm, I32NeImm, I32LtSImm, I32LtUImm, I32GtSImm, I32GtUImm, I32LeSImm, I32LeUImm, I32GeSImm, I32GeUImm,

    // A = op B.
    I32Eqz, I64Eqz, I32Clz, I32Ctz, I32Popcnt, I64Clz, I64Ctz, I64Popcnt,
    Extend8S, Extend16S, Extend32S, Extend32U,
    F32Abs, F32Neg, F32Ceil, F32Floor, F32Trunc, F32Nearest, F32Sqrt,
    F64Abs, F64Neg, F64Ceil, F64Floor, F64Trunc, F64Nearest, F64Sqrt,
    I32TruncF32S, I32TruncF32U, I32TruncF64S, I32TruncF64U, I64TruncF32S, I64TruncF32U, I64TruncF64S, I64TruncF64U,
    I32TruncSatF32S, I32TruncSatF32U, I32TruncSatF64S, I32TruncSatF64U,
    I64TruncSatF32S, I64TruncSatF32U, I64TruncSatF64S, I64TruncSatF64U,
    F32ConvertI32S, F32ConvertI32U, F32ConvertI64S, F32ConvertI64U, F32DemoteF64,
    F64ConvertI32S, F64ConvertI32U, F64ConvertI64S, F64ConvertI64U, F64PromoteF32,

    // B is the address slot, C the offset.
    Load8S, Load8U, Load16S, Load16U, Load32, Load32S, Load64,

    /// <summary>B is the global's index.</summary>
    GlobalGet,

    MemorySize,

    LastProducer = MemorySize,

    // A is the address slot, B the value's slot (or the value), C the offset.
    Store8, Store16, Store32, Store64, Store8Imm, Store32Imm,

    /// <summary>A = the delta in B, grown.</summary>
    MemoryGrow,

    /// <summary>If slot C is zero, A = B.</summary>
    Select,

    SelectReference,

    CopyReference,

    /// <summary>Copies C slots and their references from B to A.</summary>
    CopyMany,

    /// <summary>A = the source in slot B, B is the global's index.</summary>
    GlobalSet,

    GlobalGetReference,
    GlobalSetReference,
    GlobalGetVector,
    GlobalSetVector,

    // Branches go to C.
    Jump,

    /// <summary>A = B, then jump.</summary>
    MoveJump,

    BranchIfNonZero,
    BranchIfZero,

    // If A op B.
    BranchI32Eq, BranchI32Ne, BranchI32LtS, BranchI32LtU, BranchI32GtS, BranchI32GtU, BranchI32LeS, BranchI32LeU, BranchI32GeS, BranchI32GeU,

    // If A op the constant B.
    BranchI32EqImm, BranchI32NeImm, BranchI32LtSImm, BranchI32LtUImm, BranchI32GtSImm, BranchI32GtUImm,
    BranchI32LeSImm, BranchI32LeUImm, BranchI32GeSImm, BranchI32GeUImm,

    /// <summary>A is the selector's slot; B + 1 one-instruction targets follow, the default last.</summary>
    BranchTable,

    Unreachable,

    Return,

    /// <summary>Returns slot A.</summary>
    ReturnOne,

    /// <summary>A is where the callee's frame begins, B the function.</summary>
    Call,

    /// <summary>A is where the callee's frame begins, B the type, C the slot of the element index; table 0.</summary>
    CallIndirect,

    /// <summary><see cref="CallIndirect"/> through the table named by the next instruction's A.</summary>
    CallIndirectTable,

    /// <summary>A is where the values start, B the tag.</summary>
    Throw,

    /// <summary>A is the slot of the <c>exnref</c>.</summary>
    ThrowRef,

    /// <summary>Throws again what the handler at block depth A caught.</summary>
    Rethrow,

    /// <summary>A is where the arguments are, B the function.</summary>
    ReturnCall,

    /// <summary>As <see cref="CallIndirect"/>; the next instruction's A names the table.</summary>
    ReturnCallIndirect,

    /// <summary>A unit of work, inside a long stretch of code.</summary>
    Charge,

    RefNull,
    RefIsNull,
    RefFunc,

    // Operands start at slot A; B and C are the instruction's indexes.
    TableGet, TableSet, TableSize, TableGrow, TableFill, TableCopy, TableInit, ElemDrop,
    MemoryInit, DataDrop, MemoryCopy, MemoryFill,

    /// <summary>A vector instruction; see <c>WasmStore.Vector</c>.</summary>
    Vector,

    /// <summary>A is where the callee's frame begins, C the slot of the function reference.</summary>
    CallRef,

    /// <summary>A is where the arguments are, C the slot of the function reference.</summary>
    ReturnCallRef,

    // Fields and elements. StructGet: A the reference and the result, B the field's offset, C its size in bytes
    // (0 for a reference), plus 256 to extend the sign. StructSet: A the reference with the value after it, B and
    // C the same. ArrayGet and ArraySet: the reference, the index and for a set the value from A up; C is 1 to
    // extend the sign.
    StructGet,
    StructSet,
    ArrayGet,
    ArraySet,

    // The other instructions on references. Operands start at slot A, where a result goes; B and C are the
    // instruction's indexes. RefTest and RefCast: B is the type index, or minus the abstract heap type's byte;
    // C is 1 to take null and, for RefTest, 2 to negate.
    StructNew,
    StructNewDefault,
    ArrayNew,
    ArrayNewDefault,
    ArrayNewFixed,
    ArrayNewData,
    ArrayNewElem,
    ArrayLen,
    ArrayFill,
    ArrayCopy,
    ArrayInitData,
    ArrayInitElem,
    RefTest,
    RefCast,
    RefIsNotNull,
    RefAsNonNull,
    RefEq,
    RefI31,
    I31GetS,
    I31GetU,

    // The instructions after this one, up to the next of its kind, use memory A.
    UseMemory,

    // A = the 64-bit address, length or index at B, or the largest 32-bit number if it is larger. No memory or table
    // is that long, so what was out of bounds stays so, and the instruction after it can read 32 bits.
    ClampAddress,

    // What follows belongs to the threads proposal. It comes last so that the values above, which the dispatch
    // loop switches on, are the same with or without it; WasmStore.Object hands these on.

    /// <summary>An atomic instruction; see <c>WasmStore.Atomic</c>.</summary>
    Atomic,

    // The loads, the stores and memory.size of a module whose memory is shared, with the operands of the
    // ordinary ones; see <c>WasmStore.SharedAccess</c>. Kept together: they are told apart as a range.
    SharedLoad8S, SharedLoad8U, SharedLoad16S, SharedLoad16U, SharedLoad32, SharedLoad32S, SharedLoad64,
    SharedStore8, SharedStore16, SharedStore32, SharedStore64, SharedMemorySize,

    // In a module that shares a memory: the next access, which is one of those above, uses memory A.
    SharedSelect,
}

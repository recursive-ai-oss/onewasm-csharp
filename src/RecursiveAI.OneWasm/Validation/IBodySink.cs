using RecursiveAI.OneWasm.Binary;

namespace RecursiveAI.OneWasm.Validation;

/// <summary>
/// What <see cref="BodyDecoder"/> reports while it validates a body. All slots are frame offsets as laid out
/// by <see cref="Runtime.FrameLayout"/>.
/// <list type="bullet">
/// <item>Instructions in unreachable code (after <c>br</c>, <c>br_table</c>, <c>return</c> or
/// <c>unreachable</c>, up to the enclosing <c>else</c> or <c>end</c>) are validated but not reported, nor are
/// blocks that begin there. <see cref="Else"/> and <see cref="End"/> of a reported block are always reported,
/// and reporting resumes after <c>end</c>.</item>
/// <item>Of exception handling, <c>throw</c>, <c>throw_ref</c> and <c>rethrow</c> are instructions. A <c>try_table</c>
/// is a <see cref="CatchClause"/> per clause, then <see cref="TryTable"/>, and ends with <see cref="End"/>. A <c>try</c>
/// is <see cref="Try"/>, a <see cref="Catch"/> per <c>catch</c> and <c>catch_all</c>, then <see cref="End"/>; or <see cref="Try"/>
/// and <see cref="Delegate"/>.</item>
/// <item>A block is identified by its depth on the control stack: 0 is the function body.</item>
/// <item>An instruction is only reported once it has passed validation; a later error still throws, so a sink's
/// output counts only when decoding returns.</item>
/// <item>The <c>ref struct</c> arguments and their spans are valid only during the call.</item>
/// </list>
/// </summary>
internal interface IBodySink
{
    /// <summary>
    /// Whether <see cref="BodyInfo"/> is to spell out every local. A sink that does not read them gets none, as a
    /// few bytes can declare very many and spelling them out is not counted towards a look for a stop.
    /// </summary>
    static virtual bool ReadsLocals => true;

    /// <summary>Called once, first.</summary>
    void BeginBody(in BodyInfo body);

    /// <summary>Any instruction that has no method of its own, including <c>unreachable</c>, <c>nop</c> and calls.</summary>
    void Instruction(in InstructionInfo instruction);

    void Block(in BlockInfo block);

    void Loop(in BlockInfo block);

    void If(in BlockInfo block);

    /// <summary>The end of an <c>if</c>'s first arm.</summary>
    void Else(in BlockInfo block);

    /// <summary>
    /// The end of a block; at depth 0, of the function (results then lie at <see cref="BlockInfo.BaseSlot"/>,
    /// and returning moves them to offset 0).
    /// </summary>
    void End(in BlockInfo block);

    /// <summary><c>br</c>, and <c>return</c> as a branch to depth 0.</summary>
    void Branch(in BranchInfo branch);

    /// <summary><c>br_if</c>; the <c>i32</c> condition is at <paramref name="conditionSlot"/>.</summary>
    void BranchIf(int conditionSlot, in BranchInfo branch);

    /// <summary>
    /// <c>br_table</c> with the <c>i32</c> selector at <paramref name="selectorSlot"/>. Followed by
    /// <paramref name="targetCount"/> + 1 calls of <see cref="BranchTableTarget"/>, the last being the default.
    /// </summary>
    void BranchTable(int selectorSlot, int targetCount);

    void BranchTableTarget(int index, in BranchInfo branch);

    /// <summary>Called once, last. <paramref name="frameSlots"/> is the most slots the body ever uses.</summary>
    void EndBody(int frameSlots);

    /// <summary>The older form's <c>try</c>.</summary>
    void Try(in BlockInfo block);

    /// <summary>One clause of the <c>try_table</c> reported next.</summary>
    void CatchClause(in CatchInfo clause);

    /// <summary>A <c>try_table</c>, which branches treat as a block.</summary>
    void TryTable(in BlockInfo block);

    /// <summary>
    /// The end of a <c>try</c>'s body or handler and the start of the next handler, whose <paramref name="values"/>
    /// lie from <see cref="BlockInfo.BaseSlot"/>. <see cref="BlockInfo.FallsThrough"/> is about the arm that ends,
    /// and <see cref="BlockInfo.Kind"/> is that of the new one. <paramref name="tagIndex"/> is -1 for <c>catch_all</c>.
    /// </summary>
    void Catch(in BlockInfo block, int tagIndex, ReadOnlySpan<WasmValueType> values);

    /// <summary>
    /// <c>delegate</c>, which ends a <c>try</c>: what is thrown inside is handled as if thrown in the block at
    /// <paramref name="targetDepth"/> (0: by the caller).
    /// </summary>
    void Delegate(in BlockInfo block, int targetDepth);
}

/// <summary>A function about to be decoded.</summary>
internal readonly ref struct BodyInfo
{
    public required int FunctionIndex { get; init; }

    public required WasmFunctionType Type { get; init; }

    /// <summary>The types of all locals, parameters first. Empty for <see cref="EmptySink"/>, as is <see cref="LocalSlots"/>.</summary>
    public required ReadOnlySpan<WasmValueType> Locals { get; init; }

    /// <summary>The slot of each local.</summary>
    public required ReadOnlySpan<int> LocalSlots { get; init; }

    /// <summary>The first operand slot.</summary>
    public required int OperandBase { get; init; }
}

/// <summary>One instruction with its immediates.</summary>
internal readonly ref struct InstructionInfo
{
    public required Opcode Opcode { get; init; }

    /// <summary>Its position in the module, for diagnostics.</summary>
    public required int Offset { get; init; }

    /// <summary>
    /// The first free slot before the instruction runs. Operands lie just below it, at the widths their types
    /// give; the result goes where the lowest operand was.
    /// </summary>
    public required int Top { get; init; }

    /// <summary>
    /// The type the opcode alone does not give: of the value for <c>drop</c>, <c>select</c>, <c>local.*</c>,
    /// <c>global.*</c> and <c>table.*</c>; of the reference for <c>ref.null</c> and <c>ref.is_null</c>.
    /// </summary>
    public WasmValueType ValueType { get; init; }

    /// <summary>
    /// The first index immediate: local, global, function, table, data or element segment, or memory. For
    /// <c>call_indirect</c> the type; for <c>table.copy</c> the destination; for <c>table.init</c> the element
    /// segment.
    /// </summary>
    public int Index { get; init; }

    /// <summary>
    /// The second index immediate: the table of <c>call_indirect</c> and <c>table.init</c>, the source of
    /// <c>table.copy</c>.
    /// </summary>
    public int Index2 { get; init; }

    /// <summary>
    /// By opcode: a constant's bits; a load or store's offset; the slot of the local for <c>local.*</c>; for
    /// <c>call</c> and <c>call_indirect</c>, the slot of the first argument, where the callee's frame begins
    /// (the table element index of <c>call_indirect</c> is at <see cref="Top"/> - 1). The same for
    /// <c>return_call</c>, <c>return_call_indirect</c> and <c>throw</c>. <c>rethrow</c> has the handler's depth in
    /// <see cref="Index"/>, as <c>throw</c> has its tag; the <c>exnref</c> of <c>throw_ref</c> is at <see cref="Top"/> - 1.
    /// </summary>
    public ulong Value { get; init; }

    /// <summary>The high half of a <c>v128.const</c> or of a shuffle's indexes; <see cref="Value"/> is the low one.</summary>
    public ulong High { get; init; }
}

internal enum LabelKind : byte
{
    Function,
    Block,
    Loop,
    If,

    /// <summary>The body of the older form's <c>try</c>.</summary>
    Try,

    /// <summary>A <c>catch</c> handler.</summary>
    Catch,

    /// <summary>A <c>catch_all</c> handler.</summary>
    CatchAll,

    TryTable,
}

/// <summary>A clause of a <c>try_table</c>: what it catches, and where the values go before it branches.</summary>
internal readonly ref struct CatchInfo
{
    /// <summary>The tag, or -1 to catch everything.</summary>
    public required int TagIndex { get; init; }

    /// <summary>Whether the exception itself follows the values, as an <c>exnref</c>.</summary>
    public required bool KeepsException { get; init; }

    /// <summary>The label; its source slot has no meaning, as the values are not on the stack.</summary>
    public required BranchInfo Target { get; init; }
}

/// <summary>A block, at its start, <c>else</c> or end.</summary>
internal readonly ref struct BlockInfo
{
    public required LabelKind Kind { get; init; }

    public required int Depth { get; init; }

    /// <summary>The slot where the parameters start and the results end up.</summary>
    public required int BaseSlot { get; init; }

    public required ReadOnlySpan<WasmValueType> Parameters { get; init; }

    public required ReadOnlySpan<WasmValueType> Results { get; init; }

    /// <summary>For <c>if</c>, the slot of the condition.</summary>
    public int ConditionSlot { get; init; }

    /// <summary>
    /// At <c>else</c> and <c>end</c>: whether execution reaches it from the instruction before. The values are
    /// then already at <see cref="BaseSlot"/>.
    /// </summary>
    public bool FallsThrough { get; init; }
}

/// <summary>A branch: move <see cref="Values"/> from one slot to another, then go to the label.</summary>
internal readonly ref struct BranchInfo
{
    /// <summary>The target block's depth.</summary>
    public required int Depth { get; init; }

    /// <summary>A loop is entered at its start, anything else left at its end.</summary>
    public required LabelKind TargetKind { get; init; }

    public required int SourceSlot { get; init; }

    /// <summary>Never above <see cref="SourceSlot"/>.</summary>
    public required int TargetSlot { get; init; }

    /// <summary>The types of the values the branch carries.</summary>
    public required ReadOnlySpan<WasmValueType> Values { get; init; }
}

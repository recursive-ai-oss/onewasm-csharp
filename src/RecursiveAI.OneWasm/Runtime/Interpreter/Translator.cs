using RecursiveAI.OneWasm.Binary;
using RecursiveAI.OneWasm.Validation;
using RecursiveAI.OneWasm.Vectors;

namespace RecursiveAI.OneWasm.Runtime.Interpreter;

/// <summary>
/// Turns what the decoder reports into <see cref="Instruction"/>s. A <c>local.get</c> or a constant is not
/// emitted where it stands: its operand is remembered as pending, and the instruction that consumes it reads
/// the local or takes the constant directly. Pending operands are written to their slots before anything that
/// needs the frame as <see cref="FrameLayout"/> describes it (blocks, branches and calls).
/// </summary>
internal partial struct Translator : IChargedSink
{
    // Bounds the pending operands, so that every scan of them is short whatever the module does.
    private const int MaxPending = 16;

    private ModuleData _module;
    // The array instructions are built in is kept from one function to the next: growing a new one each time
    // copies a large function several times over. One that has grown past this many is let go.
    private const int MaxKeptInstructions = 32 << 10;

    [ThreadStatic]
    private static Instruction[]? s_spare;

    private Instruction[] _code;
    private int _count;

    // Instructions before this one can be reached by a jump, so they are not rewritten.
    private int _barrier;

    private Pending[] _pending;
    private int _pendingCount;

    private Label[] _labels;
    // br_table targets that need more than one instruction, by depth.
    private Dictionary<int, Stub>? _stubs;
    private List<int>? _loopStarts;
    private int _tableTargets;

    private int _parameterSlots;
    private int _resultSlots;
    private int _operandBase;
    private int _frameSlots;
    private bool _hasReferenceLocals;

    // The exception handlers, if there are any, and the region whose clauses see what the code here throws.
    private Handlers? _handlers;
    private int _region;

    /// <summary>Translates a defined function.</summary>
    public static FunctionCode Translate(ModuleData module, int functionIndex, Action? poll = null)
    {
        var charged = new ChargePoints<Translator>(new Translator
        {
            _module = module,
            _code = s_spare ?? new Instruction[32],
            _pending = new Pending[MaxPending],
            _labels = new Label[8],
        });
        s_spare = null;
        BodyDecoder.Decode(module, functionIndex, ref charged, poll);
        Translator translator = charged.Sink;
        Instruction[] instructions = translator._code.AsSpan(0, translator._count).ToArray();
        s_spare = translator._code.Length <= MaxKeptInstructions ? translator._code : null;
        HandlerTable? handlers = translator._handlers?.ToTable();
        if (handlers is not null)
        {
            HandlerTable.OfCode.Add(instructions, handlers);
        }

        return new FunctionCode
        {
            Instructions = instructions,
            HandlerBytes = handlers?.Bytes ?? 0,
            FrameSlots = translator._frameSlots,
            ParameterSlots = translator._parameterSlots,
            LocalsEnd = translator._operandBase,
            HasReferenceLocals = translator._hasReferenceLocals,
            CallUnits = 1 + Work.ForSlots((long)translator._operandBase + translator._resultSlots),
            FunctionIndex = functionIndex,
            LoopStarts = translator._loopStarts?.ToArray() ?? [],
        };
    }

    public void BeginBody(in BodyInfo body)
    {
        _parameterSlots = FrameLayout.Width(body.Type.Parameters.AsSpan());
        _resultSlots = FrameLayout.Width(body.Type.Results.AsSpan());
        _operandBase = body.OperandBase;
        for (int i = body.Type.Parameters.Length; i < body.Locals.Length; i++)
        {
            _hasReferenceLocals |= body.Locals[i].IsReference;
        }

        _labels[0] = new Label { PatchHead = -1, IfJump = -1, Region = -1 };
        _region = -1;
    }

    public void Charge() => Emit(Op.Charge, 0, 0, 0);

    public void EndBody(int frameSlots) =>
        _frameSlots = Math.Max(frameSlots, _operandBase);

    public void Block(in BlockInfo block)
    {
        Flush();
        PushLabel(block.Depth, default);
    }

    public void Loop(in BlockInfo block)
    {
        Flush();
        PushLabel(block.Depth, new Label { LoopStart = _count });
        (_loopStarts ??= []).Add(_count);
        _barrier = _count;
    }

    public void If(in BlockInfo block)
    {
        int jump = EmitCondition(block.ConditionSlot, jumpIfTrue: false);
        PushLabel(block.Depth, default);
        _labels[block.Depth].IfJump = jump;
    }

    public void Else(in BlockInfo block)
    {
        ref Label label = ref _labels[block.Depth];
        if (block.FallsThrough)
        {
            Flush();
            label.PatchHead = Emit(Op.Jump, 0, 0, label.PatchHead);
        }

        _pendingCount = 0;
        _code[label.IfJump].C = _count;
        label.IfJump = -1;
        _barrier = _count;
    }

    public void End(in BlockInfo block)
    {
        if (block.Depth == 0)
        {
            // Branches to the function's end return where they are, so only falling off it is left.
            if (block.FallsThrough)
            {
                EmitReturn(block.BaseSlot, block.Results);
            }

            EmitStubs();
            if (_labels[0].PatchClause != 0)
            {
                PatchClauses(_labels[0].PatchClause, Emit(Op.Return, 0, 0, 0));
            }

            return;
        }

        if (block.FallsThrough)
        {
            Flush();
        }

        _pendingCount = 0;
        ref Label label = ref _labels[block.Depth];
        if (block.Kind >= LabelKind.Try)
        {
            LeaveRegion(block.Depth);
        }

        if (block.Kind != LabelKind.Loop)
        {
            PatchClauses(label.PatchClause, _count);
            Patch(label.PatchHead, _count);

            if (label.IfJump >= 0)
            {
                _code[label.IfJump].C = _count;
            }

            _barrier = _count;
        }
    }

    public void Branch(in BranchInfo branch)
    {
        if (branch.Depth == 0)
        {
            EmitReturn(branch.SourceSlot, branch.Values);
        }
        else
        {
            Flush();
            EmitMoves(branch.SourceSlot, branch.TargetSlot, branch.Values);
            EmitJump(branch.Depth, branch.TargetKind);
        }

        _pendingCount = 0;
    }

    public void BranchIf(int conditionSlot, in BranchInfo branch)
    {
        bool plain = branch.Depth != 0 && (branch.SourceSlot == branch.TargetSlot || branch.Values.Length == 0);
        if (plain)
        {
            int jump = EmitCondition(conditionSlot, jumpIfTrue: true);
            Link(jump, branch.Depth, branch.TargetKind);
        }
        else
        {
            // Skip over the moves when the condition is false.
            int skip = EmitCondition(conditionSlot, jumpIfTrue: false);
            if (branch.Depth == 0)
            {
                EmitReturn(branch.SourceSlot, branch.Values);
            }
            else
            {
                EmitMoves(branch.SourceSlot, branch.TargetSlot, branch.Values);
                EmitJump(branch.Depth, branch.TargetKind);
            }

            _code[skip].C = _count;
            _barrier = _count;
        }
    }

    public void BranchTable(int selectorSlot, int targetCount)
    {
        Operand selector = Consume(selectorSlot);
        Flush();
        Emit(Op.BranchTable, Register(selector, selectorSlot), targetCount, 0);
        _tableTargets = targetCount + 1;
    }

    public void BranchTableTarget(int index, in BranchInfo branch)
    {
        // Every target of one depth moves the same values the same way, so they share the instructions.
        if (_stubs is not null && _stubs.TryGetValue(branch.Depth, out Stub shared))
        {
            _stubs[branch.Depth] = shared with { Jumps = Emit(Op.Jump, 0, 0, shared.Jumps) };
        }
        else
        {
            bool moves = branch.SourceSlot != branch.TargetSlot && branch.Values.Length != 0;
            bool single = branch.Values.Length == 1 && IsNumber(branch.Values[0]);
            if (branch.Depth == 0 && (branch.Values.Length == 0 || single))
            {
                EmitReturn(branch.SourceSlot, branch.Values);
            }
            else if (branch.Depth != 0 && !moves)
            {
                EmitJump(branch.Depth, branch.TargetKind);
            }
            else if (branch.Depth != 0 && single)
            {
                Link(Emit(Op.MoveJump, branch.TargetSlot, branch.SourceSlot, 0), branch.Depth, branch.TargetKind);
            }
            else
            {
                // It goes after the table.
                (_stubs ??= []).Add(branch.Depth, new Stub(
                    Emit(Op.Jump, 0, 0, -1), branch.TargetKind, branch.SourceSlot,
                    branch.Depth == 0 ? 0 : branch.TargetSlot, FrameLayout.Width(branch.Values),
                    branch.Values[0].IsReference));
            }
        }

        if (--_tableTargets == 0)
        {
            EmitStubs();
            _barrier = _count;
        }
    }

    public void Instruction(in InstructionInfo instruction)
    {
        Opcode opcode = instruction.Opcode;
        int top = instruction.Top;
        int index = instruction.Index;
        switch (opcode)
        {
            case Opcode.Nop:
                break;
            case Opcode.Unreachable:
                Emit(Op.Unreachable, 0, 0, 0);
                _pendingCount = 0;
                break;
            case Opcode.Return:
                throw new InvalidOperationException("return is reported as a branch.");

            case Opcode.Throw:
                Flush();
                Emit(Op.Throw, (int)instruction.Value, index, 0);
                break;
            case Opcode.ThrowRef:
                Flush();
                Emit(Op.ThrowRef, top - 1, 0, 0);
                break;
            case Opcode.Rethrow:
                Rethrow(index);
                break;
            case Opcode.ReturnCall:
                Flush();
                Emit(Op.ReturnCall, (int)instruction.Value, index, 0);
                break;
            case Opcode.ReturnCallIndirect:
                {
                    Operand element = Consume(top - 1);
                    Flush();
                    int elementSlot = Element(element, top - 1, instruction.Index2);
                    Emit(Op.ReturnCallIndirect, (int)instruction.Value, index, elementSlot);
                    Emit(Op.Unreachable, instruction.Index2, 0, 0);
                    break;
                }

            case Opcode.Call:
                Flush();
                Emit(Op.Call, (int)instruction.Value, index, 0);
                break;
            case Opcode.CallIndirect:
                {
                    Operand element = Consume(top - 1);
                    Flush();
                    int elementSlot = Element(element, top - 1, instruction.Index2);
                    Emit(instruction.Index2 == 0 ? Op.CallIndirect : Op.CallIndirectTable, (int)instruction.Value, index, elementSlot);
                    if (instruction.Index2 != 0)
                    {
                        Emit(Op.Unreachable, instruction.Index2, 0, 0);
                    }

                    break;
                }

            case Opcode.CallRef:
                Flush();
                Emit(Op.CallRef, (int)instruction.Value, 0, top - 1);
                break;
            case Opcode.ReturnCallRef:
                Flush();
                Emit(Op.ReturnCallRef, (int)instruction.Value, 0, top - 1);
                break;

            case Opcode.RefAsNonNull:
            case Opcode.RefEq:
            case Opcode.BrOnNull:
            case Opcode.BrOnNonNull:
            case >= Opcode.StructNew and <= Opcode.I31GetU:
                Object(in instruction);
                break;

            case Opcode.Drop:
                Consume(top - FrameLayout.Width(instruction.ValueType));
                break;
            case Opcode.Select:
            case Opcode.SelectTyped:
                Select(top, instruction.ValueType);
                break;

            case Opcode.LocalGet:
                LocalGet(top, (int)instruction.Value, instruction.ValueType);
                break;
            case Opcode.LocalSet:
                LocalSet(top, (int)instruction.Value, instruction.ValueType, tee: false);
                break;
            case Opcode.LocalTee:
                LocalSet(top, (int)instruction.Value, instruction.ValueType, tee: true);
                break;

            case Opcode.GlobalGet:
                Emit(
                    instruction.ValueType.IsReference ? Op.GlobalGetReference
                    : instruction.ValueType == WasmValueType.V128 ? Op.GlobalGetVector
                    : Op.GlobalGet,
                    top,
                    index,
                    0);
                break;
            case Opcode.GlobalSet:
                {
                    int slot = top - FrameLayout.Width(instruction.ValueType);
                    int source = Register(Consume(slot), slot);
                    Emit(
                        instruction.ValueType.IsReference ? Op.GlobalSetReference
                        : instruction.ValueType == WasmValueType.V128 ? Op.GlobalSetVector
                        : Op.GlobalSet,
                        source,
                        index,
                        0);
                    break;
                }

            case Opcode.I32Const:
            case Opcode.F32Const:
                Push(new Pending(top, IsConstant: true, 0, (uint)instruction.Value));
                break;
            case Opcode.I64Const:
            case Opcode.F64Const:
                Push(new Pending(top, IsConstant: true, 0, instruction.Value));
                break;

            case Opcode.I32Load:
            case Opcode.F32Load:
            case Opcode.I64Load32U:
                Load(Op.Load32, top, instruction.Value, index);
                break;
            case Opcode.I64Load:
            case Opcode.F64Load:
                Load(Op.Load64, top, instruction.Value, index);
                break;
            case Opcode.I32Load8S:
            case Opcode.I64Load8S:
                Load(Op.Load8S, top, instruction.Value, index);
                break;
            case Opcode.I32Load8U:
            case Opcode.I64Load8U:
                Load(Op.Load8U, top, instruction.Value, index);
                break;
            case Opcode.I32Load16S:
            case Opcode.I64Load16S:
                Load(Op.Load16S, top, instruction.Value, index);
                break;
            case Opcode.I32Load16U:
            case Opcode.I64Load16U:
                Load(Op.Load16U, top, instruction.Value, index);
                break;
            case Opcode.I64Load32S:
                Load(Op.Load32S, top, instruction.Value, index);
                break;
            case Opcode.I32Store:
            case Opcode.F32Store:
            case Opcode.I64Store32:
                Store(Op.Store32, top, instruction.Value, index);
                break;
            case Opcode.I64Store:
            case Opcode.F64Store:
                Store(Op.Store64, top, instruction.Value, index);
                break;
            case Opcode.I32Store8:
            case Opcode.I64Store8:
                Store(Op.Store8, top, instruction.Value, index);
                break;
            case Opcode.I32Store16:
            case Opcode.I64Store16:
                Store(Op.Store16, top, instruction.Value, index);
                break;

            case Opcode.MemorySize:
                if (_module.SharesMemory)
                {
                    Emit(Op.SharedMemorySize, top, index, 0);
                }
                else
                {
                    Use(index);
                    Emit(Op.MemorySize, top, 0, 0);
                    Done(index);
                }

                break;
            case Opcode.MemoryGrow:
                {
                    int delta = Address(Register(Consume(top - 1), top - 1), top - 1, index);
                    Emit(Op.MemoryGrow, top - 1, delta, index);
                    Widen(_module.Memories[index].Is64, top - 1);
                    break;
                }

            // The bits are already in the slot, and readers of 32-bit values truncate.
            case Opcode.I32WrapI64:
            case Opcode.I32ReinterpretF32:
            case Opcode.I64ReinterpretF64:
            case Opcode.F32ReinterpretI32:
            case Opcode.F64ReinterpretI64:
                break;

            case Opcode.RefNull:
                Emit(Op.RefNull, top, 0, 0);
                break;
            case Opcode.RefFunc:
                Emit(Op.RefFunc, top, index, 0);
                break;
            case Opcode.RefIsNull:
                Flush();
                Emit(Op.RefIsNull, top - 1, top - 1, 0);
                break;

            case Opcode.TableGet:
                Flush();
                Clamp(_module.Tables[index].Is64, top - 1);
                Emit(Op.TableGet, top - 1, index, 0);
                break;
            case Opcode.TableSet:
                Flush();
                Clamp(_module.Tables[index].Is64, top - 2);
                Emit(Op.TableSet, top - 2, index, 0);
                break;
            case Opcode.TableSize:
                Emit(Op.TableSize, top, index, 0);
                break;
            case Opcode.TableGrow:
                Flush();
                Clamp(_module.Tables[index].Is64, top - 1);
                Emit(Op.TableGrow, top - 2, index, 0);
                Widen(_module.Tables[index].Is64, top - 2);
                break;
            case Opcode.TableFill:
                Flush();
                Clamp(_module.Tables[index].Is64, top - 3);
                Clamp(_module.Tables[index].Is64, top - 1);
                Emit(Op.TableFill, top - 3, index, 0);
                break;
            case Opcode.TableCopy:
                {
                    bool to = _module.Tables[index].Is64;
                    bool from = _module.Tables[instruction.Index2].Is64;
                    Flush();
                    Clamp(to, top - 3);
                    Clamp(from, top - 2);
                    Clamp(to && from, top - 1);
                    Emit(Op.TableCopy, top - 3, index, instruction.Index2);
                    break;
                }

            case Opcode.TableInit:
                Flush();
                Clamp(_module.Tables[instruction.Index2].Is64, top - 3);
                Emit(Op.TableInit, top - 3, index, instruction.Index2);
                break;
            case Opcode.ElemDrop:
                Emit(Op.ElemDrop, 0, index, 0);
                break;
            case Opcode.MemoryInit:
                Flush();
                Clamp(_module.Memories[instruction.Index2].Is64, top - 3);
                Emit(Op.MemoryInit, top - 3, index, instruction.Index2);
                break;
            case Opcode.DataDrop:
                Emit(Op.DataDrop, 0, index, 0);
                break;
            case Opcode.MemoryCopy:
                {
                    bool to = _module.Memories[index].Is64;
                    bool from = _module.Memories[instruction.Index2].Is64;
                    Flush();
                    Clamp(to, top - 3);
                    Clamp(from, top - 2);
                    Clamp(to && from, top - 1);
                    Emit(Op.MemoryCopy, top - 3, index, instruction.Index2);
                    break;
                }

            case Opcode.MemoryFill:
                Flush();
                Clamp(_module.Memories[index].Is64, top - 3);
                Clamp(_module.Memories[index].Is64, top - 1);
                Emit(Op.MemoryFill, top - 3, index, 0);
                break;

            case >= Opcode.Atomic:
                {
                    int code = (int)instruction.Opcode - (int)Opcode.Atomic;
                    int operands = code == AtomicCodes.Fence ? 0
                        : AtomicCodes.Kind(code) switch
                        {
                            AtomicKind.Load => 1,
                            AtomicKind.CompareExchange or AtomicKind.Wait => 3,
                            _ => 2,
                        };

                    // Atomic instructions read their operands from the operands' own slots, one each.
                    Flush();
                    // Cut short with the low bits kept, which decide whether the access is aligned.
                    ulong offset = Math.Min(instruction.Value, 0xFFFF_FFF0UL | (instruction.Value & 15));
                    Emit(Op.Atomic, top - operands, code | (index << 16), (int)(uint)offset);
                    break;
                }

            case >= Opcode.Vector:
                Vector(in instruction);
                break;

            default:
                if (TryUnary(opcode, out Op unary))
                {
                    int source = Register(Consume(top - 1), top - 1);
                    Emit(unary, top - 1, source, 0);
                }
                else
                {
                    Binary(BinaryOp(opcode), top);
                }

                break;
        }
    }

    // The register of an indirect call's table index.
    private int Element(Operand element, int slot, int table)
    {
        int register = Register(element, slot);
        if (!_module.Tables[table].Is64)
        {
            return register;
        }

        Emit(Op.ClampAddress, slot, register, 0);
        return slot;
    }

    private void Vector(in InstructionInfo instruction)
    {
        int code = (int)instruction.Opcode - (int)Opcode.Vector;
        int top = instruction.Top;
        if (instruction.Opcode == Opcode.V128Const)
        {
            // Two constants, written where they belong.
            Write(new Operand(true, 0, instruction.Value), top);
            Write(new Operand(true, 0, instruction.High), top + 1);
            return;
        }

        // Vector instructions read their operands from the operands' own slots.
        Flush();
        VectorInstruction vector = VectorTable.Get(code);
        int first = top - FrameLayout.Width(vector.Parameters);
        bool accesses = vector.Shape is VectorShape.Load or VectorShape.Store
            or VectorShape.LoadLane or VectorShape.StoreLane;
        int memory = accesses ? instruction.Index : 0;
        if (accesses)
        {
            Clamp(_module.Memories[memory].Is64, first);
        }

        int immediate = vector.Shape == VectorShape.Shuffle ? instruction.Index : Offset(instruction.Value);
        Emit(Op.Vector, first, code | (instruction.Index2 << 16) | (memory << 24), immediate);
    }

    private static bool IsNumber(WasmValueType type) => !type.IsReference && type != WasmValueType.V128;

    private static bool TryUnary(Opcode opcode, out Op op)
    {
        Op? found = opcode switch
        {
            Opcode.I32Eqz => Op.I32Eqz,
            Opcode.I64Eqz => Op.I64Eqz,
            Opcode.I32Clz => Op.I32Clz,
            Opcode.I32Ctz => Op.I32Ctz,
            Opcode.I32Popcnt => Op.I32Popcnt,
            Opcode.I64Clz => Op.I64Clz,
            Opcode.I64Ctz => Op.I64Ctz,
            Opcode.I64Popcnt => Op.I64Popcnt,
            Opcode.I32Extend8S or Opcode.I64Extend8S => Op.Extend8S,
            Opcode.I32Extend16S or Opcode.I64Extend16S => Op.Extend16S,
            Opcode.I64Extend32S or Opcode.I64ExtendI32S => Op.Extend32S,
            Opcode.I64ExtendI32U => Op.Extend32U,
            >= Opcode.F32Abs and <= Opcode.F32Sqrt => Op.F32Abs + (opcode - Opcode.F32Abs),
            >= Opcode.F64Abs and <= Opcode.F64Sqrt => Op.F64Abs + (opcode - Opcode.F64Abs),
            Opcode.I32TruncF32S => Op.I32TruncF32S,
            Opcode.I32TruncF32U => Op.I32TruncF32U,
            Opcode.I32TruncF64S => Op.I32TruncF64S,
            Opcode.I32TruncF64U => Op.I32TruncF64U,
            Opcode.I64TruncF32S => Op.I64TruncF32S,
            Opcode.I64TruncF32U => Op.I64TruncF32U,
            Opcode.I64TruncF64S => Op.I64TruncF64S,
            Opcode.I64TruncF64U => Op.I64TruncF64U,
            >= Opcode.I32TruncSatF32S and <= Opcode.I64TruncSatF64U => Op.I32TruncSatF32S + (opcode - Opcode.I32TruncSatF32S),
            >= Opcode.F32ConvertI32S and <= Opcode.F64PromoteF32 => Op.F32ConvertI32S + (opcode - Opcode.F32ConvertI32S),
            _ => null,
        };
        op = found.GetValueOrDefault();
        return found.HasValue;
    }

    private static Op BinaryOp(Opcode opcode) => opcode switch
    {
        >= Opcode.I32Eq and <= Opcode.I32GeU => Op.I32Eq + (opcode - Opcode.I32Eq),
        >= Opcode.I64Eq and <= Opcode.I64GeU => Op.I64Eq + (opcode - Opcode.I64Eq),
        >= Opcode.F32Eq and <= Opcode.F32Ge => Op.F32Eq + (opcode - Opcode.F32Eq),
        >= Opcode.F64Eq and <= Opcode.F64Ge => Op.F64Eq + (opcode - Opcode.F64Eq),
        >= Opcode.I32Add and <= Opcode.I32Rotr => Op.I32Add + (opcode - Opcode.I32Add),
        >= Opcode.I64Add and <= Opcode.I64Rotr => Op.I64Add + (opcode - Opcode.I64Add),
        >= Opcode.F32Add and <= Opcode.F32Copysign => Op.F32Add + (opcode - Opcode.F32Add),
        >= Opcode.F64Add and <= Opcode.F64Copysign => Op.F64Add + (opcode - Opcode.F64Add),
        _ => throw new WasmCompileException($"Unsupported instruction 0x{(int)opcode:X}."),
    };

    private static Op? ImmediateForm(Op op) => op switch
    {
        Op.I32Add => Op.I32AddImm,
        Op.I32Sub => Op.I32SubImm,
        Op.I32Mul => Op.I32MulImm,
        Op.I32And => Op.I32AndImm,
        Op.I32Or => Op.I32OrImm,
        Op.I32Xor => Op.I32XorImm,
        Op.I32Shl => Op.I32ShlImm,
        Op.I32ShrS => Op.I32ShrSImm,
        Op.I32ShrU => Op.I32ShrUImm,
        Op.I64Add => Op.I64AddImm,
        Op.I64Sub => Op.I64SubImm,
        Op.I64Mul => Op.I64MulImm,
        Op.I64And => Op.I64AndImm,
        Op.I64Or => Op.I64OrImm,
        Op.I64Xor => Op.I64XorImm,
        Op.I64Shl => Op.I64ShlImm,
        Op.I64ShrS => Op.I64ShrSImm,
        Op.I64ShrU => Op.I64ShrUImm,
        >= Op.I32Eq and <= Op.I32GeU => Op.I32EqImm + (op - Op.I32Eq),
        _ => null,
    };

    // The comparison with its operands swapped, by position in the binary format's order.
    private static int Mirrored(int comparison) => comparison switch
    {
        2 => 4, 3 => 5, 4 => 2, 5 => 3, 6 => 8, 7 => 9, 8 => 6, 9 => 7, _ => comparison,
    };

    private static int Negated(int comparison) => comparison switch
    {
        0 => 1, 1 => 0, 2 => 8, 3 => 9, 4 => 6, 5 => 7, 6 => 4, 7 => 5, 8 => 2, _ => 3,
    };

    private void Binary(Op op, int top)
    {
        int rightSlot = top - 1;
        int leftSlot = top - 2;
        Operand right = Consume(rightSlot);
        Operand left = Consume(leftSlot);

        if (left.IsConstant && !right.IsConstant)
        {
            if (op is Op.I32Add or Op.I32Mul or Op.I32And or Op.I32Or or Op.I32Xor
                or Op.I64Add or Op.I64Mul or Op.I64And or Op.I64Or or Op.I64Xor)
            {
                (left, right, leftSlot, rightSlot) = (right, left, rightSlot, leftSlot);
            }
            else if (op is >= Op.I32Eq and <= Op.I32GeU)
            {
                op = Op.I32Eq + Mirrored(op - Op.I32Eq);
                (left, right, leftSlot, rightSlot) = (right, left, rightSlot, leftSlot);
            }
        }

        int destination = top - 2;
        int leftRegister = Register(left, leftSlot);
        if (right.IsConstant && ImmediateForm(op) is Op immediate
            && (op is < Op.I64Add or > Op.I64Rotr || (ulong)(int)right.Constant == right.Constant))
        {
            Emit(immediate, destination, leftRegister, (int)right.Constant);
        }
        else
        {
            Emit(op, destination, leftRegister, Register(right, rightSlot));
        }
    }

    // No memory reaches 2^32 bytes, so a larger 64-bit offset is as far out of bounds as the largest 32-bit one.
    private static int Offset(ulong offset) => (int)(uint)Math.Min(offset, uint.MaxValue);

    // The address as a 32-bit number in a register, clamped into its own slot if the memory's addresses are wider.
    private int Address(int register, int slot, int memory)
    {
        if (!_module.Memories[memory].Is64)
        {
            return register;
        }

        Emit(Op.ClampAddress, slot, register, 0);
        return slot;
    }

    // Loads, stores and memory.size work on memory 0; for another one they stand between two switches.
    private void Use(int memory)
    {
        if (memory != 0)
        {
            // A shared memory's accesses run outside the dispatch loop, and are told the memory another way.
            Emit(_module.SharesMemory ? Op.SharedSelect : Op.UseMemory, memory, 0, 0);
        }
    }

    private void Done(int memory)
    {
        if (memory != 0 && !_module.SharesMemory)
        {
            Emit(Op.UseMemory, 0, 0, 0);
        }
    }

    // Clamps an operand of an instruction that reads its operands from their own slots, after a flush.
    private void Clamp(bool wide, int slot)
    {
        if (wide)
        {
            Emit(Op.ClampAddress, slot, slot, 0);
        }
    }

    // memory.grow and table.grow give -1 as a 32-bit number, which is extended for a 64-bit address type.
    private void Widen(bool wide, int slot)
    {
        if (wide)
        {
            Emit(Op.Extend32S, slot, slot, 0);
        }
    }

    private void Load(Op op, int top, ulong offset, int memory)
    {
        int slot = top - 1;
        int address = Address(Register(Consume(slot), slot), slot, memory);
        Use(memory);
        Emit(_module.SharesMemory ? Shared(op) : op, slot, address, Offset(offset));
        Done(memory);
    }

    private void Store(Op op, int top, ulong offset, int memory)
    {
        Operand value = Consume(top - 1);
        Operand address = Consume(top - 2);
        int addressRegister = Address(Register(address, top - 2), top - 2, memory);
        Use(memory);
        if (value.IsConstant && op is Op.Store8 or Op.Store32 && !_module.SharesMemory)
        {
            Emit(op == Op.Store8 ? Op.Store8Imm : Op.Store32Imm, addressRegister, (int)value.Constant, Offset(offset));
        }
        else
        {
            Emit(_module.SharesMemory ? Shared(op) : op, addressRegister, Register(value, top - 1), Offset(offset));
        }

        Done(memory);
    }

    // Which accesses are to a shared memory is known from the module, so those of an ordinary one cost nothing more.
    private static Op Shared(Op op) => op switch
    {
        Op.Load8S => Op.SharedLoad8S,
        Op.Load8U => Op.SharedLoad8U,
        Op.Load16S => Op.SharedLoad16S,
        Op.Load16U => Op.SharedLoad16U,
        Op.Load32 => Op.SharedLoad32,
        Op.Load32S => Op.SharedLoad32S,
        Op.Load64 => Op.SharedLoad64,
        Op.Store8 => Op.SharedStore8,
        Op.Store16 => Op.SharedStore16,
        Op.Store32 => Op.SharedStore32,
        Op.Store64 => Op.SharedStore64,
        _ => throw new InvalidOperationException($"Not an access: {op}."),
    };

    private void Select(int top, WasmValueType type)
    {
        int width = FrameLayout.Width(type);
        int conditionSlot = top - 1;
        int secondSlot = conditionSlot - width;
        int firstSlot = secondSlot - width;
        Operand condition = Consume(conditionSlot);
        Operand second = Consume(secondSlot);
        Operand first = Consume(firstSlot);
        int conditionRegister = Register(condition, conditionSlot);
        int secondRegister = Register(second, secondSlot);

        // The first operand has to be where the result goes.
        if (first.IsConstant || first.Slot != firstSlot)
        {
            Write(first, firstSlot);
        }

        for (int i = 0; i < width; i++)
        {
            Emit(type.IsReference ? Op.SelectReference : Op.Select, firstSlot + i, secondRegister + i, conditionRegister);
        }
    }

    private void LocalGet(int top, int local, WasmValueType type)
    {
        if (IsNumber(type))
        {
            Push(new Pending(top, IsConstant: false, local, 0));
        }
        else if (type.IsReference)
        {
            Emit(Op.CopyReference, top, local, 0);
        }
        else
        {
            Emit(Op.Copy, top, local, 0);
            Emit(Op.Copy, top + 1, local + 1, 0);
        }
    }

    private void LocalSet(int top, int local, WasmValueType type, bool tee)
    {
        int slot = top - FrameLayout.Width(type);
        if (!IsNumber(type))
        {
            if (type.IsReference)
            {
                Emit(Op.CopyReference, local, slot, 0);
            }
            else
            {
                Emit(Op.Copy, local, slot, 0);
                Emit(Op.Copy, local + 1, slot + 1, 0);
            }

            return;
        }

        Operand value = Consume(slot);

        // If the last instruction made the value, it can write the local itself.
        bool redirect = !value.IsConstant && value.Slot == slot && _count > _barrier
            && _code[_count - 1].Op <= Op.LastProducer && _code[_count - 1].A == slot;
        Instruction producer = default;
        if (redirect)
        {
            producer = _code[--_count];
        }

        // Operands still reading the local's old value take their copy of it first.
        int kept = 0;
        for (int i = 0; i < _pendingCount; i++)
        {
            Pending pending = _pending[i];
            if (!pending.IsConstant && pending.Local == local)
            {
                Emit(Op.Copy, pending.Slot, local, 0);
            }
            else
            {
                _pending[kept++] = pending;
            }
        }

        _pendingCount = kept;

        if (redirect)
        {
            producer.A = local;
            Append(producer);
        }
        else if (value.IsConstant || value.Slot != local)
        {
            Write(value, local);
        }

        if (tee)
        {
            Push(new Pending(slot, IsConstant: false, local, 0));
        }
    }

    // Emits the test of the i32 at the slot and a jump whose target is still to be set, and returns where it is.
    private int EmitCondition(int conditionSlot, bool jumpIfTrue)
    {
        Operand condition = Consume(conditionSlot);
        Instruction test = default;
        bool fuse = !condition.IsConstant && condition.Slot == conditionSlot && _count > _barrier
            && _code[_count - 1].A == conditionSlot
            && _code[_count - 1].Op is (>= Op.I32Eq and <= Op.I32GeUImm) or Op.I32Eqz;
        if (fuse)
        {
            test = _code[--_count];
        }

        // These writes are to operand slots below everything the test reads.
        Flush();

        if (!fuse)
        {
            int register = Register(condition, conditionSlot);
            return Emit(jumpIfTrue ? Op.BranchIfNonZero : Op.BranchIfZero, register, 0, 0);
        }

        if (test.Op == Op.I32Eqz)
        {
            return Emit(jumpIfTrue ? Op.BranchIfZero : Op.BranchIfNonZero, test.B, 0, 0);
        }

        bool immediate = test.Op >= Op.I32EqImm;
        int comparison = test.Op - (immediate ? Op.I32EqImm : Op.I32Eq);
        if (!jumpIfTrue)
        {
            comparison = Negated(comparison);
        }

        return Emit((immediate ? Op.BranchI32EqImm : Op.BranchI32Eq) + comparison, test.B, test.C, 0);
    }

    private void EmitReturn(int sourceSlot, ReadOnlySpan<WasmValueType> types)
    {
        if (types.Length == 1 && IsNumber(types[0]))
        {
            // Read a pending operand in place, leaving the list as it is for the path that goes on.
            Operand value = Peek(sourceSlot);
            Emit(Op.ReturnOne, Register(value, sourceSlot), 0, 0);
            return;
        }

        Flush();
        EmitMoves(sourceSlot, 0, types);
        Emit(Op.Return, 0, 0, 0);
    }

    private void EmitMoves(int source, int target, ReadOnlySpan<WasmValueType> types)
    {
        if (source != target && types.Length != 0)
        {
            EmitMoves(source, target, FrameLayout.Width(types), types[0].IsReference);
        }
    }

    // One instruction however many values, so that a branch costs the same code whatever its type. Whether the
    // first is a reference matters only when it is the one value.
    private void EmitMoves(int source, int target, int width, bool reference)
    {
        if (source == target || width == 0)
        {
            return;
        }

        if (width == 1)
        {
            Emit(reference ? Op.CopyReference : Op.Copy, target, source, 0);
        }
        else
        {
            Emit(Op.CopyMany, target, source, width);
        }
    }

    // Points every jump of a chain, linked through the targets, at one place.
    private readonly void Patch(int chain, int target)
    {
        while (chain >= 0)
        {
            int next = _code[chain].C;
            _code[chain].C = target;
            chain = next;
        }
    }

    private void EmitJump(int depth, LabelKind kind) => Link(Emit(Op.Jump, 0, 0, 0), depth, kind);

    // A loop's start is known; other ends are patched later, the jumps to one chained through their targets.
    private void Link(int jump, int depth, LabelKind kind)
    {
        ref Label label = ref _labels[depth];
        if (kind == LabelKind.Loop)
        {
            _code[jump].C = label.LoopStart;
        }
        else
        {
            _code[jump].C = label.PatchHead;
            label.PatchHead = jump;
        }
    }

    private void EmitStubs()
    {
        if (_tableTargets != 0 || _stubs is null)
        {
            return;
        }

        foreach ((int depth, Stub stub) in _stubs)
        {
            Patch(stub.Jumps, _count);
            EmitMoves(stub.Source, stub.Target, stub.Width, stub.Reference);
            if (depth == 0)
            {
                Emit(Op.Return, 0, 0, 0);
            }
            else
            {
                EmitJump(depth, stub.Kind);
            }
        }

        // Clearing a dictionary costs its capacity, which every later table would pay.
        if (_stubs.Count > 16)
        {
            _stubs = null;
        }
        else
        {
            _stubs.Clear();
        }
    }

    private void PushLabel(int depth, Label label)
    {
        if (depth >= _labels.Length)
        {
            Array.Resize(ref _labels, Math.Max(depth + 1, _labels.Length * 2));
        }

        label.PatchHead = -1;
        label.IfJump = -1;
        label.Region = _region;
        _labels[depth] = label;
    }

    private void Push(Pending pending)
    {
        if (_pendingCount == MaxPending)
        {
            Flush();
        }

        _pending[_pendingCount++] = pending;
    }

    private readonly Operand Peek(int slot)
    {
        if (_pendingCount > 0 && _pending[_pendingCount - 1].Slot == slot)
        {
            Pending pending = _pending[_pendingCount - 1];
            return pending.IsConstant ? new Operand(true, 0, pending.Constant) : new Operand(false, pending.Local, 0);
        }

        return new Operand(false, slot, 0);
    }

    // Takes the operand at the slot. Operands are consumed from the top down.
    private Operand Consume(int slot)
    {
        Operand operand = Peek(slot);
        if (_pendingCount > 0 && _pending[_pendingCount - 1].Slot == slot)
        {
            _pendingCount--;
        }

        return operand;
    }

    // A slot holding the operand: a local's own, or the operand's, filled now if it is a constant.
    private int Register(Operand operand, int slot)
    {
        if (!operand.IsConstant)
        {
            return operand.Slot;
        }

        Write(operand, slot);
        return slot;
    }

    private void Write(Operand operand, int slot)
    {
        if (operand.IsConstant)
        {
            Emit(Op.Const, slot, (int)(uint)operand.Constant, (int)(uint)(operand.Constant >> 32));
        }
        else
        {
            Emit(Op.Copy, slot, operand.Slot, 0);
        }
    }

    private void Flush()
    {
        for (int i = 0; i < _pendingCount; i++)
        {
            Pending pending = _pending[i];
            Write(new Operand(pending.IsConstant, pending.Local, pending.Constant), pending.Slot);
        }

        _pendingCount = 0;
    }

    private int Emit(Op op, int a, int b, int c)
    {
        Append(new Instruction { Op = op, A = a, B = b, C = c });
        return _count - 1;
    }

    private void Append(Instruction instruction)
    {
        if (_count == _code.Length)
        {
            Array.Resize(ref _code, _count * 2);
        }

        _code[_count++] = instruction;
    }

    private readonly record struct Pending(int Slot, bool IsConstant, int Local, ulong Constant);

    private readonly record struct Operand(bool IsConstant, int Slot, ulong Constant);

    private readonly record struct Stub(int Jumps, LabelKind Kind, int Source, int Target, int Width, bool Reference);

    private struct Label
    {
        public int LoopStart;
        public int PatchHead;
        public int IfJump;

        // The region of the code here, and for a try its own and the one around it.
        public int Region;
        public int TryRegion;
        public int OuterRegion;

        // One more than the last clause waiting for the end, and than the clause of the handler being read.
        public int PatchClause;
        public int Clause;
    }
}

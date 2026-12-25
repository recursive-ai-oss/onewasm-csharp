using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using RecursiveAI.OneWasm.Binary;
using RecursiveAI.OneWasm.Runtime;
using RecursiveAI.OneWasm.Types;
using RecursiveAI.OneWasm.Vectors;

namespace RecursiveAI.OneWasm.Validation;

/// <summary>
/// Walks function bodies of one module, reusing its stacks from one body to the next. It follows the
/// validation algorithm in the specification's appendix: a stack of operand types and a stack of open blocks,
/// with no recursion. <c>default(WasmValueType)</c> stands for the unknown type of unreachable code.
/// </summary>
internal sealed partial class CodeWalker(ModuleData module)
{
    // Compiled fully at the first call. Loading is often all a process does with this code, and under tiered
    // compilation its first, instrumented form is several times slower; threads validating at once make it slower
    // still, by writing the same counters.
    private const MethodImplOptions Optimized = MethodImplOptions.AggressiveOptimization;

    // The work between two calls of a walk's poll: an instruction is a step, and so is each value of a list it
    // moves or checks, since an instruction of two bytes can have a thousand of them. A few milliseconds.
    private const long PollSteps = 1 << 20;

    /// <summary>
    /// What one item of a section, a constant expression or a body counts for beside what is in it: setting one up
    /// takes far longer than a step.
    /// </summary>
    public const long ItemSteps = 32;

    private static readonly ImmutableArray<WasmValueType>[] Single = MakeSingles();

    // Kept from body to body, so that a module of many small functions polls as often as one large one.
    private long _untilPoll = PollSteps;
    private Action? _poll;
    private CancellationToken _cancellation;

    // Set for a walk in turns, which gives its thread back after each poll; see Run.
    private bool _pauses;
    private bool _pauseDue;

    private readonly ModuleData _module = module;

    // The try_table whose catch clauses are being checked. One can be as long as its body and each of its clauses
    // can name a thousand values, so a walk in turns may pause between two of them.
    private int _clauses;
    private ImmutableArray<WasmValueType> _tryParameters;
    private ImmutableArray<WasmValueType> _tryResults;
    private bool _tryLive;

    // Its clauses with long labels that have been checked, with the room their values take: one repeated is not
    // checked again. No more are remembered than this; the rest are checked every time.
    private const int MostRememberedClauses = 1 << 16;
    private Dictionary<(bool Keeps, ImmutableArray<WasmValueType> Values, ImmutableArray<WasmValueType> Types), int>? _checkedClauses;

    private Reader _reader;

    private WasmValueType[] _operands = new WasmValueType[16];
    private int _count;
    private int _slots;
    private int _peakSlots;
    private int _operandBase;

    private Frame[] _frames = new Frame[8];
    private int _frameCount;

    // What the last br_if to a long label left: its types on top of this many operands, none of which has been
    // popped while _low is not below it. Another br_if to the same label then has nothing to look at, where
    // popping and pushing a thousand values each time would let a small module take seconds.
    private ImmutableArray<WasmValueType> _settled;
    private int _settledCount;
    private int _settledWidth;
    private int _low;

    // Locals are kept as the runs the binary declares, so that validating a function costs what its bytes
    // cost and not its number of locals.
    private LocalRun[] _runs = new LocalRun[8];
    private int _runCount;
    private int _localCount;
    private int _parameterCount;

    // A local whose type has no default value must be set before it is read, and is unset again where the
    // block that set it ends. Tracked only in functions that declare one.
    private bool _requiresSet;
    private readonly HashSet<int> _set = [];
    private readonly List<int> _setOrder = [];

    // In a constant expression, how many globals may be read; -1 in a function body.
    private int _constantGlobals = -1;

    private bool OutOfOperands => _frames[_frameCount - 1] is { Unreachable: true } frame && _count == frame.Height;

    private bool Live => _frames[_frameCount - 1] is { Reported: true, Unreachable: false };

    private int Top => _operandBase + _slots;

    /// <summary>
    /// Sets what can stop the constant expressions this walker reads. One walker reads all those of a module, so
    /// that a million short ones are polled as often as one long one.
    /// </summary>
    public void StopWith(Action? poll, CancellationToken cancellationToken)
    {
        _poll = poll;
        _cancellation = cancellationToken;
    }

    /// <summary>Counts work done outside the instructions, for the loops over a module's items.</summary>
    public void Count(long steps) => Spend(steps);

    /// <summary>Validates the body of a defined function and reports it to <paramref name="sink"/>.</summary>
    public void Body<TSink>(int functionIndex, ref TSink sink, CancellationToken cancellationToken, Action? poll = null)
        where TSink : struct, IBodySink
    {
        _pauses = _pauseDue = false;
        Enter(functionIndex, ref sink, poll, cancellationToken);
        Run(ref sink);
    }

    /// <summary>Whether a body was entered and <see cref="Run"/> has yet to reach its end.</summary>
    public bool InBody { get; private set; }

    /// <summary>
    /// Starts on a body that is validated in turns: each call of <see cref="Run"/> returns after a few
    /// milliseconds at most, and the next goes on where it stopped.
    /// </summary>
    public void EnterPausing<TSink>(int functionIndex, ref TSink sink, Action poll, CancellationToken cancellationToken)
        where TSink : struct, IBodySink
    {
        _pauses = true;
        Enter(functionIndex, ref sink, poll, cancellationToken);
    }

    [MethodImpl(Optimized)]
    private void Enter<TSink>(int functionIndex, ref TSink sink, Action? poll, CancellationToken cancellationToken)
        where TSink : struct, IBodySink
    {
        WasmFunctionType type = _module.Types[_module.FunctionTypes[functionIndex]].Function!;
        _constantGlobals = -1;
        _requiresSet = false;
        _clauses = 0;
        _checkedClauses = null;

        // Not HashSet.Clear, which costs as much as the largest function before this one needed.
        Unset(0);
        ByteRange body = _module.Bodies[functionIndex - _module.ImportedFunctionCount];
        _reader = new Reader(_module.Bytes, body.Offset, body.Offset + body.Length) { Features = _module.Features };
        _cancellation = cancellationToken;
        _poll = poll;
        cancellationToken.ThrowIfCancellationRequested();
        ReadLocals(type);
        _count = _slots = _peakSlots = 0;
        _frameCount = 0;
        _settled = default;
        PushFrame(LabelKind.Function, [], type.Results, true);

        WasmValueType[] locals = [];
        int[] localSlots = [];
        if (TSink.ReadsLocals)
        {
            (locals, localSlots) = ExpandLocals();
        }

        sink.BeginBody(new BodyInfo
        {
            FunctionIndex = functionIndex,
            Type = type,
            Locals = locals,
            LocalSlots = localSlots,
            OperandBase = _operandBase,
        });

        InBody = true;
        Spend(ItemSteps);
    }

    /// <summary>Goes on with the body entered; false when it paused before the end.</summary>
    [MethodImpl(Optimized)]
    public bool Run<TSink>(ref TSink sink)
        where TSink : struct, IBodySink
    {
        while (_frameCount != 0)
        {
            if (_pauseDue)
            {
                _pauseDue = false;
                return false;
            }

            if (_clauses > 0)
            {
                CatchClauses(ref sink);
                continue;
            }

            Spend(1);
            Instruction(ref sink);
        }

        if (!_reader.AtEnd)
        {
            throw _reader.Error("section size mismatch");
        }

        sink.EndBody(_operandBase + _peakSlots);
        InBody = false;
        return true;
    }

    [MethodImpl(Optimized)]
    private void ReadLocals(WasmFunctionType type)
    {
        _runCount = 0;
        long count = 0;
        long slots = 0;
        foreach (WasmValueType parameter in type.Parameters)
        {
            AddRun(parameter, 1, ref count, ref slots);
        }

        for (int groups = _reader.Count(2); groups > 0; groups--)
        {
            // A group of no locals takes two bytes, so a body can have millions.
            Spend(1);
            uint number = _reader.U32();
            WasmValueType local = _reader.ValueType(_module.Types);
            _requiresSet |= number != 0 && !local.IsDefaultable;
            AddRun(local, number, ref count, ref slots);
        }

        if (count - type.Parameters.Length > uint.MaxValue)
        {
            throw _reader.Error("too many locals");
        }

        if (count > _module.Limits.MaxLocals)
        {
            throw new WasmLimitException(WasmLimitKind.Locals, $"A function has more than {_module.Limits.MaxLocals} locals.");
        }

        CheckStack(slots);
        _localCount = (int)count;
        _parameterCount = type.Parameters.Length;
        _operandBase = (int)slots;
    }

    [MethodImpl(Optimized)]
    private void AddRun(WasmValueType type, uint number, ref long count, ref long slots)
    {
        if (number == 0)
        {
            return;
        }

        // Past the limit the body is refused, so nothing more is stored; the total is still summed, to tell
        // "too many locals" for a module from a limit.
        if (count + number <= _module.Limits.MaxLocals)
        {
            if (_runCount == _runs.Length)
            {
                Array.Resize(ref _runs, _runCount * 2);
            }

            _runs[_runCount++] = new LocalRun((int)(count + number), (int)count, (int)slots, type);
        }

        count += number;
        slots += (long)number * FrameLayout.Width(type);
    }

    [MethodImpl(Optimized)]
    private (WasmValueType[] Types, int[] Slots) ExpandLocals()
    {
        var types = new WasmValueType[_localCount];
        int[] slots = new int[_localCount];
        for (int r = 0; r < _runCount; r++)
        {
            LocalRun run = _runs[r];
            for (int i = run.Start; i < run.End; i++)
            {
                types[i] = run.Type;
                slots[i] = run.Slot + ((i - run.Start) * FrameLayout.Width(run.Type));
            }
        }

        return (types, slots);
    }

    [MethodImpl(Optimized)]
    private (WasmValueType Type, int Slot, int Index) Local()
    {
        uint index = _reader.U32();
        if (index >= (uint)_localCount)
        {
            throw _reader.Error("unknown local");
        }

        int low = 0;
        int high = _runCount - 1;
        while (low < high)
        {
            int middle = (low + high) >> 1;
            if (index < _runs[middle].End)
            {
                high = middle;
            }
            else
            {
                low = middle + 1;
            }
        }

        LocalRun run = _runs[low];
        return (run.Type, run.Slot + (((int)index - run.Start) * FrameLayout.Width(run.Type)), (int)index);
    }

    [MethodImpl(Optimized)]
    private void CheckStack(long slots)
    {
        if (slots > _module.Limits.MaxStackSlots)
        {
            throw new WasmLimitException(
                WasmLimitKind.CallDepth, $"A function needs more than {_module.Limits.MaxStackSlots} stack slots.");
        }
    }

    // Counted where the work is, inside an instruction too: a table or a try_table can be as long as its body.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Spend(long steps)
    {
        if ((_untilPoll -= steps) < 0)
        {
            Poll();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void Poll()
    {
        _untilPoll = PollSteps;
        _pauseDue = _pauses;
        _cancellation.ThrowIfCancellationRequested();
        _poll?.Invoke();
    }

    [MethodImpl(Optimized)]
    private void Push(WasmValueType type)
    {
        if (_count == _operands.Length)
        {
            Array.Resize(ref _operands, _count * 2);
        }

        _operands[_count++] = type;
        _slots += FrameLayout.Width(type);
        if (_slots > _peakSlots)
        {
            _peakSlots = _slots;
            CheckStack((long)_operandBase + _slots);
        }
    }

    [MethodImpl(Optimized)]
    private void Push(ReadOnlySpan<WasmValueType> types)
    {
        Spend(types.Length);
        foreach (WasmValueType type in types)
        {
            Push(type);
        }
    }

    [MethodImpl(Optimized)]
    private WasmValueType Pop()
    {
        ref readonly Frame frame = ref _frames[_frameCount - 1];
        if (_count == frame.Height)
        {
            return frame.Unreachable ? default : throw _reader.Error("type mismatch");
        }

        WasmValueType type = _operands[--_count];
        if (_count < _low)
        {
            _low = _count;
        }

        _slots -= FrameLayout.Width(type);
        return type;
    }

    [MethodImpl(Optimized)]
    private WasmValueType Pop(WasmValueType expected)
    {
        WasmValueType actual = Pop();
        return actual == expected || actual == default ? actual : Subsumed(actual, expected);
    }

    // Apart, so that the usual case, the very type expected, stays small.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private WasmValueType Subsumed(WasmValueType actual, WasmValueType expected) =>
        actual.Matches(expected) ? actual : throw _reader.Error("type mismatch");

    [MethodImpl(Optimized)]
    private void Pop(ReadOnlySpan<WasmValueType> types)
    {
        Spend(types.Length);
        for (int i = types.Length - 1; i >= 0; i--)
        {
            Pop(types[i]);
        }
    }

    [MethodImpl(Optimized)]
    private void SetUnreachable()
    {
        ref Frame frame = ref _frames[_frameCount - 1];
        _count = frame.Height;
        _low = Math.Min(_low, _count);
        _slots = frame.SlotHeight;
        frame.Unreachable = true;
    }

    [MethodImpl(Optimized)]
    private void PushFrame(
        LabelKind kind, ImmutableArray<WasmValueType> parameters, ImmutableArray<WasmValueType> results, bool reported)
    {
        if (_frameCount > _module.Limits.MaxNestingDepth)
        {
            throw new WasmLimitException(
                WasmLimitKind.Nesting, $"Blocks are nested more than {_module.Limits.MaxNestingDepth} deep.");
        }

        if (_frameCount == _frames.Length)
        {
            Array.Resize(ref _frames, _frameCount * 2);
        }

        _frames[_frameCount++] = new Frame
        {
            Kind = kind,
            Parameters = parameters,
            Results = results,
            Height = _count,
            SlotHeight = _slots,
            SetHeight = _setOrder.Count,
            Reported = reported,
        };
        Push(parameters.AsSpan());
    }

    [MethodImpl(Optimized)]
    private (ImmutableArray<WasmValueType> Parameters, ImmutableArray<WasmValueType> Results) BlockType()
    {
        byte first = _reader.Peek();
        if (first == 0x40)
        {
            _reader.Position++;
            return ([], []);
        }

        // A single byte with bit 6 set and bit 7 clear is a negative number: a value type, not a type index.
        if ((first & 0xC0) == 0x40)
        {
            WasmValueType single = _reader.ValueType(_module.Types);
            return ([], single.Definition is null && single == new WasmValueType(single.Code) ? Single[single.Code] : [single]);
        }

        long index = _reader.S33();
        if (index < 0)
        {
            throw _reader.Error("malformed value type");
        }

        if (index >= _module.Types.Length)
        {
            throw _reader.Error("unknown type");
        }

        WasmFunctionType type = _module.Types[(int)index].Function ?? throw _reader.Error("type mismatch: not a function type");
        return (type.Parameters, type.Results);
    }

    [MethodImpl(Optimized)]
    private BlockInfo Info(int depth, bool fallsThrough = false, int conditionSlot = 0)
    {
        ref readonly Frame frame = ref _frames[depth];
        return new BlockInfo
        {
            Kind = frame.Kind,
            Depth = depth,
            BaseSlot = _operandBase + frame.SlotHeight,
            Parameters = frame.Parameters.AsSpan(),
            Results = frame.Results.AsSpan(),
            ConditionSlot = conditionSlot,
            FallsThrough = fallsThrough,
        };
    }

    /// <summary>The depth of the block a label names (0 is the innermost label).</summary>
    [MethodImpl(Optimized)]
    private int Label()
    {
        uint label = _reader.U32();
        return label < (uint)_frameCount ? _frameCount - 1 - (int)label : throw _reader.Error("unknown label");
    }

    [MethodImpl(Optimized)]
    private ImmutableArray<WasmValueType> LabelTypes(int depth) =>
        _frames[depth].Kind == LabelKind.Loop ? _frames[depth].Parameters : _frames[depth].Results;

    // The values a branch carries are on top of the stack.
    [MethodImpl(Optimized)]
    private BranchInfo BranchTo(int depth)
    {
        ImmutableArray<WasmValueType> types = LabelTypes(depth);
        return BranchTo(depth, types, FrameLayout.Width(types.AsSpan()));
    }

    [MethodImpl(Optimized)]
    private BranchInfo BranchTo(int depth, ImmutableArray<WasmValueType> types, int width) =>
        new()
        {
            Depth = depth,
            TargetKind = _frames[depth].Kind,
            SourceSlot = Top - width,
            TargetSlot = _operandBase + _frames[depth].SlotHeight,
            Values = types.AsSpan(),
        };

    // The most types a br_table label has before it is worth remembering which lists were checked.
    private const int ShortLabel = 8;

    // Checks a br_table label against the stack without changing it, so the next label sees the same stack.
    [MethodImpl(Optimized)]
    private void CheckLabel(ImmutableArray<WasmValueType> types)
    {
        ref readonly Frame frame = ref _frames[_frameCount - 1];
        int available = _count - frame.Height;
        Spend(types.Length);
        if (available < types.Length && !frame.Unreachable)
        {
            throw _reader.Error("type mismatch");
        }

        for (int i = 1; i <= Math.Min(available, types.Length); i++)
        {
            WasmValueType actual = _operands[_count - i];
            if (actual != default && !actual.Matches(types[^i]))
            {
                throw _reader.Error("type mismatch");
            }
        }
    }

    [MethodImpl(Optimized)]
    private void CheckBlockEnd(in Frame frame)
    {
        Pop(frame.Results.AsSpan());
        if (_count != frame.Height)
        {
            throw _reader.Error("type mismatch");
        }
    }

    [MethodImpl(Optimized)]
    private int Index(int count, string unknown)
    {
        uint index = _reader.U32();
        return index < (uint)count ? (int)index : throw _reader.Error(unknown);
    }

    [MethodImpl(Optimized)]
    private int Table() => Index(_module.Tables.Length, "unknown table");

    [MethodImpl(Optimized)]
    private int ElementSegment() => Index(_module.Elements.Length, "unknown elem segment");

    [MethodImpl(Optimized)]
    private int DataSegment()
    {
        uint index = _reader.U32();
        if (_module.DataCount < 0)
        {
            throw _reader.Error("data count section required");
        }

        return index < (uint)_module.DataCount ? (int)index : throw _reader.Error("unknown data segment");
    }

    private WasmValueType MemoryAddress(int memory) => _module.Memories[memory].Is64 ? WasmValueType.I64 : WasmValueType.I32;

    private WasmValueType TableAddress(int table) => _module.Tables[table].Is64 ? WasmValueType.I64 : WasmValueType.I32;

    // A copy's length has the smaller of the two address types (specification section "memory.copy").
    private static WasmValueType Smaller(WasmValueType first, WasmValueType second) =>
        first == WasmValueType.I32 ? first : second;

    [MethodImpl(Optimized)]
    private int Memory() => Index(_module.Memories.Length, "unknown memory");

    // Specification section "Memory Instructions": bit 6 of the alignment field says that a memory index
    // follows, and the offset is as wide as the memory's addresses.
    [MethodImpl(Optimized)]
    private ulong MemoryArgument(int naturalAlignment, out int memory, out WasmValueType address, bool atomic = false)
    {
        uint alignment = _reader.U32();
        uint index = 0;
        if (alignment >= 0x40)
        {
            if (alignment >= 0x80)
            {
                throw _reader.Error("malformed memop flags");
            }

            alignment -= 0x40;
            index = _reader.U32();
        }

        ulong offset = _reader.U64();
        if (index >= (uint)_module.Memories.Length)
        {
            throw _reader.Error("unknown memory");
        }

        memory = (int)index;
        bool wide = _module.Memories[memory].Is64;
        address = wide ? WasmValueType.I64 : WasmValueType.I32;
        if (!wide && offset > uint.MaxValue)
        {
            throw _reader.Error("offset out of range");
        }

        if (atomic)
        {
            return alignment == (uint)naturalAlignment ? offset : throw _reader.Error("atomic alignment must be natural");
        }

        return alignment <= (uint)naturalAlignment
            ? offset
            : throw _reader.Error("alignment must not be larger than natural");
    }

    [MethodImpl(Optimized)]
    private void Instruction<TSink>(ref TSink sink)
        where TSink : struct, IBodySink
    {
        int offset = _reader.Position;
        if (_reader.AtEnd)
        {
            throw _reader.Error("unexpected end of section or function: END opcode expected");
        }

        int code = _reader.Byte();
        if (_constantGlobals >= 0 && !IsConstant(code))
        {
            throw Reader.Error("constant expression required", offset);
        }

        if (code == 0xFB && (_module.Features & WasmFeatures.Gc) != 0)
        {
            uint extended = _reader.U32();
            code = extended <= 0x1E ? (0xFB << 16) | (int)extended : throw Reader.Error("illegal opcode", offset);
            if (_constantGlobals >= 0 && !IsConstant(code))
            {
                throw Reader.Error("constant expression required", offset);
            }

            Gc(ref sink, (Opcode)code, offset, Live, Top);
            return;
        }
        else if (code == 0xFC)
        {
            uint extended = _reader.U32();
            code = extended <= 0x11 ? (0xFC << 16) | (int)extended : throw Reader.Error("illegal opcode", offset);
        }
        else if (code == 0xFD)
        {
            uint extended = _reader.U32();
            code = VectorTable.Find(extended) is not null
                ? (int)Opcode.Vector | (int)extended : throw Reader.Error("illegal opcode", offset);
            if (_constantGlobals >= 0 && code != (int)Opcode.V128Const)
            {
                throw Reader.Error("constant expression required", offset);
            }

            Vector(ref sink, code, offset, Live, Top);
            return;
        }

        else if (code == 0xFE && (_module.Features & WasmFeatures.Threads) != 0)
        {
            uint extended = _reader.U32();
            code = AtomicCodes.IsDefined(extended)
                ? (int)Opcode.Atomic | (int)extended : throw Reader.Error("illegal opcode", offset);
            Atomic(ref sink, code, offset, Live, Top);
            return;
        }

        var opcode = (Opcode)code;
        bool live = Live;
        int top = Top;
        WasmValueType valueType = default;
        int index = 0;
        int index2 = 0;
        ulong value = 0;
        switch (opcode)
        {
            case Opcode.Unreachable:
                Emit(ref sink, live, opcode, offset, top);
                SetUnreachable();
                return;

            case Opcode.Nop:
                break;

            case Opcode.Block:
            case Opcode.Loop:
            case Opcode.If:
            {
                (ImmutableArray<WasmValueType> parameters, ImmutableArray<WasmValueType> results) = BlockType();
                int condition = 0;
                if (opcode == Opcode.If)
                {
                    Pop(WasmValueType.I32);
                    condition = Top;
                }

                Pop(parameters.AsSpan());
                LabelKind kind = opcode == Opcode.Block ? LabelKind.Block
                    : opcode == Opcode.Loop ? LabelKind.Loop : LabelKind.If;
                PushFrame(kind, parameters, results, live);
                if (live)
                {
                    BlockInfo info = Info(_frameCount - 1, true, condition);
                    if (kind == LabelKind.Block)
                    {
                        sink.Block(info);
                    }
                    else if (kind == LabelKind.Loop)
                    {
                        sink.Loop(info);
                    }
                    else
                    {
                        sink.If(info);
                    }
                }

                return;
            }

            case Opcode.Try:
            {
                (ImmutableArray<WasmValueType> parameters, ImmutableArray<WasmValueType> results) = BlockType();
                Pop(parameters.AsSpan());
                PushFrame(LabelKind.Try, parameters, results, live);
                if (live)
                {
                    sink.Try(Info(_frameCount - 1, true));
                }

                return;
            }

            case Opcode.TryTable:
                TryTable(ref sink, live);
                return;

            case Opcode.Catch:
            case Opcode.CatchAll:
            {
                ref Frame frame = ref _frames[_frameCount - 1];
                if (frame.Kind is not (LabelKind.Try or LabelKind.Catch))
                {
                    throw Reader.Error("unexpected catch", offset);
                }

                bool fallsThrough = !frame.Unreachable;
                CheckBlockEnd(frame);
                Unset(frame.SetHeight);
                int tag = -1;
                ImmutableArray<WasmValueType> values = [];
                if (opcode == Opcode.Catch)
                {
                    tag = Index(_module.Tags.Length, "unknown tag");
                    values = _module.Types[_module.Tags[tag]].Function!.Parameters;
                }

                _slots = frame.SlotHeight;
                frame.Unreachable = false;
                frame.Kind = opcode == Opcode.Catch ? LabelKind.Catch : LabelKind.CatchAll;
                if (frame.Reported)
                {
                    sink.Catch(Info(_frameCount - 1, fallsThrough), tag, values.AsSpan());
                }

                Push(values.AsSpan());
                return;
            }

            case Opcode.Delegate:
            {
                Frame frame = _frames[_frameCount - 1];
                if (frame.Kind != LabelKind.Try)
                {
                    throw Reader.Error("unexpected delegate", offset);
                }

                bool fallsThrough = !frame.Unreachable;
                CheckBlockEnd(frame);
                Unset(frame.SetHeight);

                // The label counts from outside the try.
                uint label = _reader.U32();
                if (label >= (uint)(_frameCount - 1))
                {
                    throw _reader.Error("unknown label");
                }

                if (frame.Reported)
                {
                    sink.Delegate(Info(_frameCount - 1, fallsThrough), _frameCount - 2 - (int)label);
                }

                _frameCount--;
                Push(frame.Results.AsSpan());
                return;
            }

            case Opcode.Throw:
            {
                index = Index(_module.Tags.Length, "unknown tag");
                Pop(_module.Types[_module.Tags[index]].Function!.Parameters.AsSpan());
                Emit(ref sink, live, opcode, offset, top, index: index, value: (ulong)Top);
                SetUnreachable();
                return;
            }

            case Opcode.ThrowRef:
                Pop(WasmValueType.ExnRef);
                Emit(ref sink, live, opcode, offset, top);
                SetUnreachable();
                return;

            case Opcode.Rethrow:
            {
                int depth = Label();
                if (_frames[depth].Kind is not (LabelKind.Catch or LabelKind.CatchAll))
                {
                    throw _reader.Error("invalid rethrow label");
                }

                Emit(ref sink, live, opcode, offset, top, index: depth);
                SetUnreachable();
                return;
            }

            case Opcode.ReturnCall:
            case Opcode.ReturnCallIndirect:
            case Opcode.ReturnCallRef:
            {
                WasmFunctionType callee = Callee(opcode, out index, out index2);
                // A tail call returns what the callee returns.
                if (!Match(callee.Results, _frames[0].Results))
                {
                    throw _reader.Error("type mismatch");
                }

                Pop(callee.Parameters.AsSpan());
                Emit(ref sink, live, opcode, offset, top, index: index, index2: index2, value: (ulong)Top);
                SetUnreachable();
                return;
            }

            case Opcode.Else:
            {
                ref Frame frame = ref _frames[_frameCount - 1];
                if (frame.Kind != LabelKind.If || frame.HasElse)
                {
                    throw Reader.Error("unexpected else", offset);
                }

                bool fallsThrough = !frame.Unreachable;
                CheckBlockEnd(frame);
                Unset(frame.SetHeight);
                _slots = frame.SlotHeight;
                frame.Unreachable = false;
                frame.HasElse = true;
                if (frame.Reported)
                {
                    sink.Else(Info(_frameCount - 1, fallsThrough));
                }

                Push(frame.Parameters.AsSpan());
                return;
            }

            case Opcode.End:
            {
                Frame frame = _frames[_frameCount - 1];
                bool fallsThrough = !frame.Unreachable;
                CheckBlockEnd(frame);
                Unset(frame.SetHeight);

                // Without an else, the parameters are what a false condition leaves as results.
                if (frame.Kind == LabelKind.If && !frame.HasElse && !Match(frame.Parameters, frame.Results))
                {
                    throw Reader.Error("type mismatch", offset);
                }

                if (frame.Reported)
                {
                    sink.End(Info(_frameCount - 1, fallsThrough));
                }

                if (--_frameCount != 0)
                {
                    Push(frame.Results.AsSpan());
                }

                return;
            }

            case Opcode.Br:
            case Opcode.Return:
            {
                int depth = opcode == Opcode.Br ? Label() : 0;
                ImmutableArray<WasmValueType> types = LabelTypes(depth);
                CheckLabel(types);
                if (live)
                {
                    sink.Branch(BranchTo(depth));
                }

                SetUnreachable();
                return;
            }

            case Opcode.BrIf:
            {
                int depth = Label();
                Pop(WasmValueType.I32);
                int condition = Top;
                ImmutableArray<WasmValueType> types = LabelTypes(depth);
                bool settled = types == _settled && _count == _settledCount && _low >= _count
                    && _count - _frames[_frameCount - 1].Height >= types.Length;
                if (!settled)
                {
                    Pop(types.AsSpan());
                    Push(types.AsSpan());
                    if (types.Length > ShortLabel)
                    {
                        _settled = types;
                        _low = _settledCount = _count;
                        _settledWidth = FrameLayout.Width(types.AsSpan());
                    }
                }

                if (live)
                {
                    sink.BranchIf(
                        condition, types.Length > ShortLabel ? BranchTo(depth, types, _settledWidth) : BranchTo(depth));
                }

                return;
            }

            case Opcode.BrTable:
            {
                // The targets and the default each take at least one byte.
                int targets = _reader.Count();
                Pop(WasmValueType.I32);
                if (live)
                {
                    sink.BranchTable(Top, targets);
                }

                int arity = -1;
                int width = 0;

                // Labels with the same list of types are checked and measured once: a table can name a long
                // list once for every byte.
                ImmutableArray<WasmValueType> previous = default;
                Dictionary<ImmutableArray<WasmValueType>, int>? widths = null;
                for (int i = 0; i <= targets; i++)
                {
                    Spend(1);
                    int depth = Label();
                    ImmutableArray<WasmValueType> types = LabelTypes(depth);
                    if (arity >= 0 && types.Length != arity)
                    {
                        throw _reader.Error("type mismatch");
                    }

                    arity = types.Length;
                    if (types != previous)
                    {
                        if (arity <= ShortLabel)
                        {
                            CheckLabel(types);
                            width = FrameLayout.Width(types.AsSpan());
                        }
                        else if (!(widths ??= []).TryGetValue(types, out width))
                        {
                            CheckLabel(types);
                            widths.Add(types, width = FrameLayout.Width(types.AsSpan()));
                        }

                        previous = types;
                    }

                    if (live)
                    {
                        sink.BranchTableTarget(i, BranchTo(depth, types, width));
                    }
                }

                SetUnreachable();
                return;
            }

            case Opcode.Call:
            case Opcode.CallIndirect:
            case Opcode.CallRef:
            {
                WasmFunctionType callee = Callee(opcode, out index, out index2);
                Pop(callee.Parameters.AsSpan());
                value = (ulong)Top;
                Push(callee.Results.AsSpan());
                break;
            }

            case Opcode.Drop:
                valueType = Pop();
                break;

            case Opcode.Select:
            {
                Pop(WasmValueType.I32);
                WasmValueType second = Pop();
                WasmValueType first = Pop();
                if (first.IsReference || second.IsReference || (first != second && first != default && second != default))
                {
                    throw _reader.Error("type mismatch");
                }

                valueType = first == default ? second : first;
                Push(valueType);
                break;
            }

            case Opcode.SelectTyped:
                if (_reader.U32() != 1)
                {
                    throw _reader.Error("invalid result arity");
                }

                valueType = _reader.ValueType(_module.Types);
                Pop(WasmValueType.I32);
                Pop(valueType);
                Pop(valueType);
                Push(valueType);
                break;

            case Opcode.LocalGet:
            case Opcode.LocalSet:
            case Opcode.LocalTee:
            {
                (valueType, int slot, index) = Local();
                value = (ulong)slot;
                if (_requiresSet && !valueType.IsDefaultable && index >= _parameterCount)
                {
                    if (opcode == Opcode.LocalGet)
                    {
                        if (!_set.Contains(index))
                        {
                            throw _reader.Error("uninitialized local");
                        }
                    }
                    else if (_set.Add(index))
                    {
                        _setOrder.Add(index);
                    }
                }

                if (opcode != Opcode.LocalGet)
                {
                    Pop(valueType);
                }

                if (opcode != Opcode.LocalSet)
                {
                    Push(valueType);
                }

                break;
            }

            case Opcode.GlobalGet:
            case Opcode.GlobalSet:
            {
                index = Index(_constantGlobals < 0 ? _module.Globals.Length : _constantGlobals, "unknown global");
                WasmGlobalType global = _module.Globals[index].Type;
                valueType = global.ValueType;
                if (_constantGlobals >= 0 && global.Mutable)
                {
                    throw Reader.Error("constant expression required", offset);
                }

                if (opcode == Opcode.GlobalGet)
                {
                    Push(valueType);
                }
                else
                {
                    if (!global.Mutable)
                    {
                        throw _reader.Error("global is immutable");
                    }

                    Pop(valueType);
                }

                break;
            }

            case Opcode.TableGet:
            case Opcode.TableSet:
                index = Table();
                valueType = _module.Tables[index].ElementType;
                if (opcode == Opcode.TableGet)
                {
                    Pop(TableAddress(index));
                    Push(valueType);
                }
                else
                {
                    Pop(valueType);
                    Pop(TableAddress(index));
                }

                break;

            case >= Opcode.I32Load and <= Opcode.I64Load32U:
            {
                value = MemoryArgument(opcode switch
                {
                    Opcode.I64Load or Opcode.F64Load => 3,
                    Opcode.I32Load or Opcode.F32Load or Opcode.I64Load32S or Opcode.I64Load32U => 2,
                    Opcode.I32Load16S or Opcode.I32Load16U or Opcode.I64Load16S or Opcode.I64Load16U => 1,
                    _ => 0,
                }, out index, out WasmValueType address);
                Pop(address);
                Push(opcode switch
                {
                    Opcode.F32Load => WasmValueType.F32,
                    Opcode.F64Load => WasmValueType.F64,
                    Opcode.I32Load or (>= Opcode.I32Load8S and <= Opcode.I32Load16U) => WasmValueType.I32,
                    _ => WasmValueType.I64,
                });
                break;
            }

            case >= Opcode.I32Store and <= Opcode.I64Store32:
            {
                value = MemoryArgument(opcode switch
                {
                    Opcode.I64Store or Opcode.F64Store => 3,
                    Opcode.I32Store or Opcode.F32Store or Opcode.I64Store32 => 2,
                    Opcode.I32Store16 or Opcode.I64Store16 => 1,
                    _ => 0,
                }, out index, out WasmValueType address);
                Pop(opcode switch
                {
                    Opcode.F32Store => WasmValueType.F32,
                    Opcode.F64Store => WasmValueType.F64,
                    Opcode.I32Store or Opcode.I32Store8 or Opcode.I32Store16 => WasmValueType.I32,
                    _ => WasmValueType.I64,
                });
                Pop(address);
                break;
            }

            case Opcode.MemorySize:
                index = Memory();
                Push(MemoryAddress(index));
                break;

            case Opcode.MemoryGrow:
                index = Memory();
                Pop(MemoryAddress(index));
                Push(MemoryAddress(index));
                break;

            case Opcode.I32Const:
                value = (uint)_reader.S32();
                Push(WasmValueType.I32);
                break;

            case Opcode.I64Const:
                value = (ulong)_reader.S64();
                Push(WasmValueType.I64);
                break;

            case Opcode.F32Const:
                value = _reader.Fixed32();
                Push(WasmValueType.F32);
                break;

            case Opcode.F64Const:
                value = _reader.Fixed64();
                Push(WasmValueType.F64);
                break;

            case Opcode.RefNull:
                valueType = _reader.Reference(_module.Types, nonNull: false);
                Push(valueType);
                break;

            case Opcode.RefIsNull:
                valueType = PopReference();
                Push(WasmValueType.I32);
                break;

            case Opcode.RefFunc:
                index = Index(_module.FunctionTypes.Length, "unknown function");
                if (_constantGlobals < 0 && !_module.IsDeclaredFunction(index))
                {
                    throw _reader.Error("undeclared function reference");
                }

                valueType = new WasmValueType(_module.Types[_module.FunctionTypes[index]], true);
                Push(valueType);
                break;

            case Opcode.RefEq:
                RequireGc(offset);
                Pop(WasmValueType.EqRef);
                Pop(WasmValueType.EqRef);
                Push(WasmValueType.I32);
                break;

            case Opcode.RefAsNonNull:
                RequireGc(offset);
                valueType = PopReference().AsNonNull();
                Push(valueType);
                break;

            case Opcode.BrOnNull:
            {
                RequireGc(offset);
                int depth = Label();
                valueType = PopReference();
                ImmutableArray<WasmValueType> types = LabelTypes(depth);
                Pop(types.AsSpan());
                Push(types.AsSpan());
                if (live)
                {
                    // The test leaves its i32 in the number half of the reference's own slot.
                    int condition = Top;
                    Emit(ref sink, live, opcode, offset, condition + 1);
                    sink.BranchIf(condition, BranchTo(depth));
                }

                Push(valueType.AsNonNull());
                return;
            }

            case Opcode.BrOnNonNull:
            {
                RequireGc(offset);
                int depth = Label();
                ImmutableArray<WasmValueType> types = LabelTypes(depth);
                if (types.Length == 0 || !types[^1].IsReference)
                {
                    throw _reader.Error("type mismatch");
                }

                valueType = PopReference();
                Push(valueType.AsNonNull());
                Pop(types.AsSpan());
                Push(types.AsSpan());
                if (live)
                {
                    Emit(ref sink, live, opcode, offset, Top);
                    sink.BranchIf(Top - 1, BranchTo(depth));
                }

                Pop();
                return;
            }

            case Opcode.MemoryInit:
                index = DataSegment();
                index2 = Memory();
                Pop(WasmValueType.I32);
                Pop(WasmValueType.I32);
                Pop(MemoryAddress(index2));
                break;

            case Opcode.DataDrop:
                index = DataSegment();
                break;

            case Opcode.MemoryCopy:
                index = Memory();
                index2 = Memory();
                Pop(Smaller(MemoryAddress(index), MemoryAddress(index2)));
                Pop(MemoryAddress(index2));
                Pop(MemoryAddress(index));
                break;

            case Opcode.MemoryFill:
                index = Memory();
                Pop(MemoryAddress(index));
                Pop(WasmValueType.I32);
                Pop(MemoryAddress(index));
                break;

            case Opcode.TableInit:
                index = ElementSegment();
                index2 = Table();
                valueType = _module.Tables[index2].ElementType;
                if (!_module.Elements.Type(index).Matches(valueType))
                {
                    throw _reader.Error("type mismatch");
                }

                Pop(WasmValueType.I32);
                Pop(WasmValueType.I32);
                Pop(TableAddress(index2));
                break;

            case Opcode.ElemDrop:
                index = ElementSegment();
                break;

            case Opcode.TableCopy:
                index = Table();
                index2 = Table();
                valueType = _module.Tables[index].ElementType;
                if (!_module.Tables[index2].ElementType.Matches(valueType))
                {
                    throw _reader.Error("type mismatch");
                }

                Pop(Smaller(TableAddress(index), TableAddress(index2)));
                Pop(TableAddress(index2));
                Pop(TableAddress(index));
                break;

            case Opcode.TableGrow:
                index = Table();
                valueType = _module.Tables[index].ElementType;
                Pop(TableAddress(index));
                Pop(valueType);
                Push(TableAddress(index));
                break;

            case Opcode.TableSize:
                index = Table();
                valueType = _module.Tables[index].ElementType;
                Push(TableAddress(index));
                break;

            case Opcode.TableFill:
                index = Table();
                valueType = _module.Tables[index].ElementType;
                Pop(TableAddress(index));
                Pop(valueType);
                Pop(TableAddress(index));
                break;

            default:
                Numeric(code, offset);
                break;
        }

        Emit(ref sink, live, opcode, offset, top, valueType, index, index2, value);
    }

    private bool Match(ImmutableArray<WasmValueType> types, ImmutableArray<WasmValueType> wanted)
    {
        if (types.Length != wanted.Length)
        {
            return false;
        }

        // An instruction of two bytes, a tail call, can compare a thousand values here.
        Spend(types.Length);

        for (int i = 0; i < types.Length; i++)
        {
            if (!types[i].Matches(wanted[i]))
            {
                return false;
            }
        }

        return true;
    }

    // The instructions of typed references that have no prefix of their own.
    private void RequireGc(int offset)
    {
        if ((_module.Features & WasmFeatures.Gc) == 0)
        {
            throw Reader.Error("illegal opcode", offset);
        }
    }

    // Any reference, or the unknown value of unreachable code, which is then known to be a reference.
    private WasmValueType PopReference()
    {
        WasmValueType type = Pop();
        return type == default ? WasmValueType.BottomReference
            : type.IsReference ? type : throw _reader.Error("type mismatch");
    }

    private void Unset(int height)
    {
        while (_setOrder.Count > height)
        {
            _set.Remove(_setOrder[^1]);
            _setOrder.RemoveAt(_setOrder.Count - 1);
        }
    }

    private static bool IsConstant(int code) => (Opcode)code is Opcode.End or Opcode.I32Const or Opcode.I64Const
        or Opcode.F32Const or Opcode.F64Const or Opcode.RefNull or Opcode.RefFunc or Opcode.GlobalGet
        or Opcode.I32Add or Opcode.I32Sub or Opcode.I32Mul or Opcode.I64Add or Opcode.I64Sub or Opcode.I64Mul
        or Opcode.StructNew or Opcode.StructNewDefault or Opcode.ArrayNew or Opcode.ArrayNewDefault
        or Opcode.ArrayNewFixed or Opcode.RefI31 or Opcode.AnyConvertExtern or Opcode.ExternConvertAny
        || code is 0xFB or 0xFD;

    /// <summary>
    /// Walks a constant expression that starts at <paramref name="start"/> and reports it like a body without
    /// locals. Returns the position after its <c>end</c>.
    /// </summary>
    public int Constant<TSink>(int start, int end, WasmValueType type, int globals, ref TSink sink)
        where TSink : struct, IBodySink
    {
        _reader = new Reader(_module.Bytes, start, end) { Features = _module.Features };
        _constantGlobals = globals;
        _requiresSet = false;
        _localCount = _operandBase = 0;
        _count = _slots = _peakSlots = 0;
        _frameCount = 0;
        ImmutableArray<WasmValueType> results = [type];
        PushFrame(LabelKind.Function, [], results, true);
        sink.BeginBody(new BodyInfo
        {
            FunctionIndex = -1,
            Type = new WasmFunctionType([], results.AsSpan()),
            Locals = [],
            LocalSlots = [],
            OperandBase = 0,
        });
        while (_frameCount != 0)
        {
            Spend(1);
            Instruction(ref sink);
        }

        sink.EndBody(_peakSlots);
        return _reader.Position;
    }

    // Reads what a call names and pops what picks the callee: a table element index or a function reference.
    [MethodImpl(Optimized)]
    private WasmFunctionType Callee(Opcode opcode, out int index, out int table)
    {
        table = 0;
        if (opcode is Opcode.Call or Opcode.ReturnCall)
        {
            index = Index(_module.FunctionTypes.Length, "unknown function");
            return _module.Types[_module.FunctionTypes[index]].Function!;
        }

        if (opcode is Opcode.CallRef or Opcode.ReturnCallRef)
        {
            RequireGc(_reader.Position - 1);
        }

        index = Index(_module.Types.Length, "unknown type");
        TypeDefinition type = _module.Types[index];
        WasmFunctionType callee = type.Function ?? throw _reader.Error("type mismatch: not a function type");
        if (opcode is Opcode.CallRef or Opcode.ReturnCallRef)
        {
            Pop(new WasmValueType(type, false));
        }
        else
        {
            table = Table();
            if (!_module.Tables[table].ElementType.Matches(WasmValueType.FuncRef))
            {
                throw _reader.Error("type mismatch");
            }

            Pop(TableAddress(table));
        }

        return callee;
    }

    // The clauses are checked against the labels around the try_table (specification section "try_table").
    [MethodImpl(Optimized)]
    private void TryTable<TSink>(ref TSink sink, bool live)
        where TSink : struct, IBodySink
    {
        (_tryParameters, _tryResults) = BlockType();
        _tryLive = live;
        _clauses = _reader.Count(2);
        CatchClauses(ref sink);
    }

    // The clauses still to check, and after the last one the block itself. Returns early when a pause is due.
    [MethodImpl(Optimized)]
    private void CatchClauses<TSink>(ref TSink sink)
        where TSink : struct, IBodySink
    {
        bool live = _tryLive;
        for (; _clauses > 0; _clauses--)
        {
            if (_pauseDue)
            {
                return;
            }

            byte kind = _reader.Byte();
            if (kind > 3)
            {
                throw _reader.Error("malformed catch clause");
            }

            int tag = -1;
            ImmutableArray<WasmValueType> values = [];
            if (kind < 2)
            {
                tag = Index(_module.Tags.Length, "unknown tag");
                values = _module.Types[_module.Tags[tag]].Function!.Parameters;
            }

            bool keeps = (kind & 1) != 0;
            int depth = Label();
            ImmutableArray<WasmValueType> types = LabelTypes(depth);
            int width;
            if (types.Length <= ShortLabel)
            {
                CheckClause(keeps, values, types);
                width = FrameLayout.Width(types.AsSpan());
            }
            else if ((_checkedClauses ??= []).TryGetValue((keeps, values, types), out width))
            {
                Spend(1);
            }
            else
            {
                CheckClause(keeps, values, types);
                width = FrameLayout.Width(types.AsSpan());
                if (_checkedClauses.Count < MostRememberedClauses)
                {
                    _checkedClauses.Add((keeps, values, types), width);
                }
            }

            if (live)
            {
                // The values arrive at the label without having been on the stack, so the frame must hold them.
                int height = _frames[depth].SlotHeight + width;
                if (height > _peakSlots)
                {
                    _peakSlots = height;
                    CheckStack((long)_operandBase + height);
                }

                int slot = _operandBase + _frames[depth].SlotHeight;
                sink.CatchClause(new CatchInfo
                {
                    TagIndex = tag,
                    KeepsException = keeps,
                    Target = new BranchInfo
                    {
                        Depth = depth,
                        TargetKind = _frames[depth].Kind,
                        SourceSlot = slot,
                        TargetSlot = slot,
                        Values = types.AsSpan(),
                    },
                });
            }
        }

        _checkedClauses = null;
        Pop(_tryParameters.AsSpan());
        PushFrame(LabelKind.TryTable, _tryParameters, _tryResults, live);
        if (live)
        {
            sink.TryTable(Info(_frameCount - 1, true));
        }
    }

    // What a clause hands its label must be what the label takes.
    private void CheckClause(bool keeps, ImmutableArray<WasmValueType> values, ImmutableArray<WasmValueType> types)
    {
        Spend(1 + types.Length);
        if (types.Length != values.Length + (keeps ? 1 : 0)
            || !Match(values, types.RemoveRange(values.Length, types.Length - values.Length))
            || (keeps && !WasmValueType.ExnRef.AsNonNull().Matches(types[^1])))
        {
            throw _reader.Error("type mismatch");
        }
    }

    [MethodImpl(Optimized)]
    private static void Emit<TSink>(
        ref TSink sink, bool live, Opcode opcode, int offset, int top,
        WasmValueType valueType = default, int index = 0, int index2 = 0, ulong value = 0)
        where TSink : struct, IBodySink
    {
        if (live)
        {
            sink.Instruction(new InstructionInfo
            {
                Opcode = opcode,
                Offset = offset,
                Top = top,
                ValueType = valueType,
                Index = index,
                Index2 = index2,
                Value = value,
            });
        }
    }

    [MethodImpl(Optimized)]
    private void Unary(WasmValueType operand, WasmValueType result)
    {
        Pop(operand);
        Push(result);
    }

    [MethodImpl(Optimized)]
    private void Binary(WasmValueType operand, WasmValueType result)
    {
        Pop(operand);
        Pop(operand);
        Push(result);
    }

    // Instructions without immediates, by the opcode ranges of the binary format.
    [MethodImpl(Optimized)]
    private void Numeric(int code, int offset)
    {
        WasmValueType i32 = WasmValueType.I32;
        WasmValueType i64 = WasmValueType.I64;
        WasmValueType f32 = WasmValueType.F32;
        WasmValueType f64 = WasmValueType.F64;
        switch (code)
        {
            case 0x45: Unary(i32, i32); break;
            case >= 0x46 and <= 0x4F: Binary(i32, i32); break;
            case 0x50: Unary(i64, i32); break;
            case >= 0x51 and <= 0x5A: Binary(i64, i32); break;
            case >= 0x5B and <= 0x60: Binary(f32, i32); break;
            case >= 0x61 and <= 0x66: Binary(f64, i32); break;
            case >= 0x67 and <= 0x69: Unary(i32, i32); break;
            case >= 0x6A and <= 0x78: Binary(i32, i32); break;
            case >= 0x79 and <= 0x7B: Unary(i64, i64); break;
            case >= 0x7C and <= 0x8A: Binary(i64, i64); break;
            case >= 0x8B and <= 0x91: Unary(f32, f32); break;
            case >= 0x92 and <= 0x98: Binary(f32, f32); break;
            case >= 0x99 and <= 0x9F: Unary(f64, f64); break;
            case >= 0xA0 and <= 0xA6: Binary(f64, f64); break;
            case 0xA7: Unary(i64, i32); break;
            case 0xA8 or 0xA9: Unary(f32, i32); break;
            case 0xAA or 0xAB: Unary(f64, i32); break;
            case 0xAC or 0xAD: Unary(i32, i64); break;
            case 0xAE or 0xAF: Unary(f32, i64); break;
            case 0xB0 or 0xB1: Unary(f64, i64); break;
            case 0xB2 or 0xB3: Unary(i32, f32); break;
            case 0xB4 or 0xB5: Unary(i64, f32); break;
            case 0xB6: Unary(f64, f32); break;
            case 0xB7 or 0xB8: Unary(i32, f64); break;
            case 0xB9 or 0xBA: Unary(i64, f64); break;
            case 0xBB: Unary(f32, f64); break;
            case 0xBC: Unary(f32, i32); break;
            case 0xBD: Unary(f64, i64); break;
            case 0xBE: Unary(i32, f32); break;
            case 0xBF: Unary(i64, f64); break;
            case 0xC0 or 0xC1: Unary(i32, i32); break;
            case >= 0xC2 and <= 0xC4: Unary(i64, i64); break;
            case 0xFC0000 or 0xFC0001: Unary(f32, i32); break;
            case 0xFC0002 or 0xFC0003: Unary(f64, i32); break;
            case 0xFC0004 or 0xFC0005: Unary(f32, i64); break;
            case 0xFC0006 or 0xFC0007: Unary(f64, i64); break;
            default: throw Reader.Error("illegal opcode", offset);
        }
    }

    private static ImmutableArray<WasmValueType>[] MakeSingles()
    {
        var singles = new ImmutableArray<WasmValueType>[0x80];
        foreach (WasmValueType type in (ReadOnlySpan<WasmValueType>)
            [
                WasmValueType.I32, WasmValueType.I64, WasmValueType.F32, WasmValueType.F64, WasmValueType.V128,
                WasmValueType.FuncRef, WasmValueType.ExternRef, WasmValueType.AnyRef, WasmValueType.EqRef,
                WasmValueType.I31Ref, WasmValueType.StructRef, WasmValueType.ArrayRef, new(0x69), new(0x71), new(0x72),
                new(0x73), new(0x74),
            ])
        {
            singles[type.Code] = [type];
        }

        return singles;
    }

    private readonly record struct LocalRun(int End, int Start, int Slot, WasmValueType Type);

    private struct Frame
    {
        public LabelKind Kind;
        public ImmutableArray<WasmValueType> Parameters;
        public ImmutableArray<WasmValueType> Results;
        public int Height;
        public int SlotHeight;
        public int SetHeight;
        public bool Reported;
        public bool Unreachable;
        public bool HasElse;
    }
}

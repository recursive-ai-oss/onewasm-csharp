using System.Text;
using RecursiveAI.OneWasm.Binary;

namespace RecursiveAI.OneWasm.Text;

// Instructions (specification section "Instructions" of the text format). Plain and folded forms may nest in
// each other to any depth, so the open ones are kept in a list, not on the host stack.
internal sealed partial class ModuleEncoder
{
    private readonly List<Frame> _frames = [];
    private readonly List<string?> _labels = [];
    private readonly Dictionary<string, List<int>> _labelDepths = new(StringComparer.Ordinal);
    private Space _locals = new("local");

    private enum FrameKind
    {
        /// <summary>"block", "loop" or "try_table" waiting for "end".</summary>
        Block,

        /// <summary>"if" waiting for "else" or "end".</summary>
        If,

        /// <summary>After the "else" of a plain "if".</summary>
        Else,

        /// <summary>"(op ...": its operands, then the instruction.</summary>
        FoldedPlain,

        /// <summary>"(block ...", "(loop ..." or "(try_table ...".</summary>
        FoldedBlock,

        /// <summary>"(if ..." reading its condition, before "(then".</summary>
        Condition,
        Then,
        FoldedElse,

        // The older exception form: plain "try", then after "catch" and after "catch_all".
        Try,
        Catch,
        CatchAll,

        // "(try ...": before "(do", inside it, after it, inside a clause, after a "catch", and after what must
        // be last.
        TryHead,
        FoldedDo,
        TryArms,
        FoldedCatch,
        FoldedCatchAll,
        TryCatches,
        TryDone,
        TryDelegated,
    }

    private readonly record struct Frame(FrameKind Kind, byte[]? Pending, string? Label);

    private void Function()
    {
        _locals = new Space("local");
        var names = new List<string?>();
        uint type = TypeUse(names, out uint parameters);
        _functionSection.Count++;
        _functionSection.Bytes.Unsigned(type);

        // Parameters given only by "(type x)" have no names.
        for (int i = 0; i < names.Count; i++)
        {
            _locals.Add(this, names[i]);
        }

        for (uint i = (uint)names.Count; i < parameters; i++)
        {
            _locals.Add(this, null);
        }

        var locals = new List<ValType>();
        while (TryOpen("local"))
        {
            if (TryId() is { } id)
            {
                _locals.Add(this, id);
                locals.Add(ValueType());
            }
            else
            {
                while (Current.Kind != TokenKind.Close)
                {
                    _locals.Add(this, null);
                    locals.Add(ValueType());
                }
            }

            Close();
        }

        // The binary format groups neighbouring locals of one type.
        var groups = new ByteWriter();
        uint groupCount = 0;
        for (int i = 0, next; i < locals.Count; i = next)
        {
            for (next = i + 1; next < locals.Count && locals[next] == locals[i]; next++)
            {
            }

            groups.Unsigned((uint)(next - i));
            WriteType(groups, locals[i]);
            groupCount++;
        }

        var body = new ByteWriter();
        body.Unsigned(groupCount);
        body.Bytes(groups.Span);
        Instructions(body, single: false);
        body.Byte((int)Opcode.End);
        _codeSection.Count++;
        _codeSection.Bytes.Prefixed(body.Span);
        _locals = new Space("local");
    }

    private void ConstantExpression(ByteWriter into, bool single = false)
    {
        Instructions(into, single);
        into.Byte((int)Opcode.End);
    }

    // Reads instructions up to the ")" that ends them, which stays; with single, one folded instruction.
    private void Instructions(ByteWriter into, bool single)
    {
        var scratch = new ByteWriter();
        while (true)
        {
            Token token = Current;
            FrameKind? top = _frames.Count == 0 ? null : _frames[^1].Kind;
            if (token.Kind == TokenKind.Close)
            {
                if (top is null)
                {
                    return;
                }

                CloseFolded(into);
                if (single && _frames.Count == 0)
                {
                    return;
                }
            }
            else if (token.Kind == TokenKind.Open)
            {
                _at++;
                if (top == FrameKind.Condition && IsWord("then"))
                {
                    _at++;
                    Frame condition = _frames[^1];
                    into.Bytes(condition.Pending);
                    PushLabel(condition.Label);
                    _frames[^1] = new Frame(FrameKind.Then, null, condition.Label);
                }
                else if (top is FrameKind.TryHead or FrameKind.TryArms or FrameKind.TryCatches)
                {
                    TryPart(into);
                }
                else if (top is FrameKind.TryDone or FrameKind.TryDelegated)
                {
                    throw Unexpected();
                }
                else
                {
                    Folded(into, scratch);
                }
            }
            else if (token.Kind == TokenKind.Word && top is not (FrameKind.FoldedPlain or FrameKind.Condition
                or FrameKind.TryHead or FrameKind.TryArms or FrameKind.TryCatches or FrameKind.TryDone or FrameKind.TryDelegated))
            {
                Plain(into);
            }
            else
            {
                throw Unexpected();
            }
        }
    }

    private void CloseFolded(ByteWriter into)
    {
        Frame frame = _frames[^1];
        switch (frame.Kind)
        {
            case FrameKind.FoldedPlain:
                into.Bytes(frame.Pending);
                break;
            case FrameKind.FoldedDo:
            case FrameKind.FoldedCatch:
                _at++;
                _frames[^1] = frame with { Kind = frame.Kind == FrameKind.FoldedDo ? FrameKind.TryArms : FrameKind.TryCatches };
                return;
            case FrameKind.FoldedCatchAll:
                _at++;
                _frames[^1] = frame with { Kind = FrameKind.TryDone };
                return;
            case FrameKind.TryArms:
            case FrameKind.TryCatches:
            case FrameKind.TryDone:
                into.Byte((int)Opcode.End);
                PopLabel();
                break;
            case FrameKind.TryDelegated:
                // "delegate" has ended the block already.
                break;
            case FrameKind.FoldedBlock:
            case FrameKind.FoldedElse:
                if (frame.Kind == FrameKind.FoldedElse)
                {
                    // The first ")" ends "(else", the second the "if".
                    _at++;
                    if (Current.Kind != TokenKind.Close)
                    {
                        throw Unexpected();
                    }
                }

                into.Byte((int)Opcode.End);
                PopLabel();
                break;
            case FrameKind.Then:
                _at++;
                if (TryOpen("else"))
                {
                    into.Byte((int)Opcode.Else);
                    _frames[^1] = frame with { Kind = FrameKind.FoldedElse };
                    return;
                }

                if (Current.Kind != TokenKind.Close)
                {
                    throw Unexpected();
                }

                into.Byte((int)Opcode.End);
                PopLabel();
                break;
            default:
                throw Unexpected();
        }

        _at++;
        _frames.RemoveAt(_frames.Count - 1);
    }

    private void Push(Frame frame)
    {
        if (_frames.Count >= _limits.MaxNestingDepth)
        {
            throw new WasmLimitException(WasmLimitKind.Nesting, "Instructions are nested too deeply.");
        }

        _frames.Add(frame);
    }

    private void PushLabel(string? label)
    {
        if (label is not null)
        {
            if (!_labelDepths.TryGetValue(label, out List<int>? depths))
            {
                _labelDepths[label] = depths = [];
            }

            depths.Add(_labels.Count);
        }

        _labels.Add(label);
    }

    private void PopLabel()
    {
        if (_labels[^1] is { } label)
        {
            List<int> depths = _labelDepths[label];
            depths.RemoveAt(depths.Count - 1);
        }

        _labels.RemoveAt(_labels.Count - 1);
    }

    // After "(".
    private void Folded(ByteWriter into, ByteWriter scratch)
    {
        Instruction instruction = NextInstruction(out bool isStructured);
        if (!isStructured)
        {
            scratch.Clear();
            Operation(instruction, scratch);
            Push(new Frame(FrameKind.FoldedPlain, scratch.Span.ToArray(), null));
            return;
        }

        if (instruction.Code is Opcode.Else or Opcode.End or Opcode.Catch or Opcode.CatchAll or Opcode.Delegate)
        {
            _at--;
            throw Unexpected();
        }

        string? label = TryId();
        if (instruction.Code == Opcode.If)
        {
            scratch.Clear();
            Header(instruction.Code, scratch);
            Push(new Frame(FrameKind.Condition, scratch.Span.ToArray(), label));
        }
        else
        {
            Header(instruction.Code, into);
            Push(new Frame(instruction.Code == Opcode.Try ? FrameKind.TryHead : FrameKind.FoldedBlock, null, label));
            PushLabel(label);
        }
    }

    private void Plain(ByteWriter into)
    {
        Instruction instruction = NextInstruction(out bool isStructured);
        if (!isStructured)
        {
            Operation(instruction, into);
            return;
        }

        Opcode code = instruction.Code;
        if (code is Opcode.Catch or Opcode.CatchAll or Opcode.Delegate)
        {
            TryClause(code, into);
            return;
        }

        if (code is Opcode.Else or Opcode.End)
        {
            Frame frame = _frames.Count == 0 ? default : _frames[^1];
            bool fits = _frames.Count > 0
                && (code == Opcode.Else ? frame.Kind == FrameKind.If : frame.Kind is FrameKind.Block or FrameKind.If or FrameKind.Else
                    or FrameKind.Try or FrameKind.Catch or FrameKind.CatchAll);
            if (!fits)
            {
                _at--;
                throw Unexpected();
            }

            if (TryId() is { } id && id != frame.Label)
            {
                _at--;
                throw Error("mismatching label");
            }

            into.Byte((int)code);
            if (code == Opcode.Else)
            {
                _frames[^1] = frame with { Kind = FrameKind.Else };
            }
            else
            {
                _frames.RemoveAt(_frames.Count - 1);
                PopLabel();
            }

            return;
        }

        string? label = TryId();
        Header(code, into);
        Push(new Frame(code switch { Opcode.If => FrameKind.If, Opcode.Try => FrameKind.Try, _ => FrameKind.Block }, null, label));
        PushLabel(label);
    }

    // "catch", "catch_all" or "delegate" of a plain "try".
    private void TryClause(Opcode code, ByteWriter into)
    {
        Frame frame = _frames.Count == 0 ? default : _frames[^1];
        bool fits = _frames.Count > 0
            && (frame.Kind == FrameKind.Try || (frame.Kind == FrameKind.Catch && code != Opcode.Delegate));
        if (!fits)
        {
            _at--;
            throw Unexpected();
        }

        if (code == Opcode.Delegate)
        {
            _frames.RemoveAt(_frames.Count - 1);
            Delegate(into);
            return;
        }

        WriteCode(into, code);
        if (code == Opcode.Catch)
        {
            into.Unsigned(Index(_tags));
        }

        _frames[^1] = frame with { Kind = code == Opcode.Catch ? FrameKind.Catch : FrameKind.CatchAll };
    }

    // Its label counts from outside the try.
    private void Delegate(ByteWriter into)
    {
        PopLabel();
        WriteCode(into, Opcode.Delegate);
        into.Unsigned(Label());
    }

    // After "(" inside "(try": "do", or a clause once that has been read.
    private void TryPart(ByteWriter into)
    {
        Frame frame = _frames[^1];
        if (frame.Kind == FrameKind.TryHead)
        {
            if (!IsWord("do"))
            {
                throw Unexpected();
            }

            _at++;
            _frames[^1] = frame with { Kind = FrameKind.FoldedDo };
        }
        else if (IsWord("catch"))
        {
            _at++;
            WriteCode(into, Opcode.Catch);
            into.Unsigned(Index(_tags));
            _frames[^1] = frame with { Kind = FrameKind.FoldedCatch };
        }
        else if (IsWord("catch_all"))
        {
            _at++;
            WriteCode(into, Opcode.CatchAll);
            _frames[^1] = frame with { Kind = FrameKind.FoldedCatchAll };
        }
        else if (IsWord("delegate") && frame.Kind == FrameKind.TryArms)
        {
            _at++;
            Delegate(into);
            Close();
            _frames[^1] = frame with { Kind = FrameKind.TryDelegated };
        }
        else
        {
            throw Unexpected();
        }
    }

    private Instruction NextInstruction(out bool isStructured)
    {
        if (Current.Kind != TokenKind.Word
            || !InstructionNames.ByName.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(Text(Current), out Instruction instruction))
        {
            throw Error("unknown operator");
        }

        _at++;
        isStructured = instruction.Immediate == Immediate.Structured;
        return instruction;
    }

    // The opcode, block type and catch clauses of "block", "loop", "if" or "try_table", after the label.
    private void Header(Opcode code, ByteWriter into)
    {
        WriteCode(into, code);
        if (At("type"))
        {
            into.Signed(TypeUse(null, out _, namesAllowed: false));
        }
        else
        {
            var parameters = new List<ValType>();
            var results = new List<ValType>();
            ParametersAndResults(parameters, null, results);
            if (parameters.Count == 0 && results.Count <= 1)
            {
                if (results.Count == 0)
                {
                    into.Byte(0x40);
                }
                else
                {
                    WriteType(into, results[0]);
                }
            }
            else
            {
                into.Signed(FunctionTypeIndex([.. parameters], [.. results]));
            }
        }

        if (code != (Opcode)0x1F)
        {
            return;
        }

        // The clauses' labels are those outside the try_table (specification section "try_table").
        var catches = new ByteWriter();
        uint count = 0;
        while (true)
        {
            int kind = At("catch") ? 0 : At("catch_ref") ? 1 : At("catch_all") ? 2 : At("catch_all_ref") ? 3 : -1;
            if (kind < 0)
            {
                break;
            }

            _at += 2;
            catches.Byte(kind);
            if (kind < 2)
            {
                catches.Unsigned(Index(_tags));
            }

            catches.Unsigned(Label());
            Close();
            count++;
        }

        into.Unsigned(count);
        into.Bytes(catches.Span);
    }

    private uint Label()
    {
        if (Current.Kind == TokenKind.Word && char.IsAsciiDigit(_text[Current.Start]))
        {
            return (uint)Unsigned(uint.MaxValue);
        }

        string name = TryId() ?? throw Unexpected();
        return _labelDepths.TryGetValue(name, out List<int>? depths) && depths.Count > 0
            ? (uint)(_labels.Count - 1 - depths[^1])
            : throw Error($"unknown label {name}");
    }

    private static void WriteCode(ByteWriter into, Opcode code)
    {
        int value = (int)code;
        if (value > 0xFF)
        {
            into.Byte(value >> 16);
            into.Unsigned((uint)(value & 0xFFFF));
        }
        else
        {
            into.Byte(value);
        }
    }

    private uint OptionalIndex(Space space) => AtIndex() ? Index(space) : 0;

    // An instruction with its immediates; the name is read.
    private void Operation(Instruction instruction, ByteWriter into)
    {
        Opcode code = instruction.Code;
        switch (instruction.Immediate)
        {
            case Immediate.Select:
                if (!At("result"))
                {
                    WriteCode(into, code);
                    return;
                }

                var types = new List<ValType>();
                ParametersAndResults(null, null, types);
                WriteCode(into, Opcode.SelectTyped);
                into.Unsigned((uint)types.Count);
                foreach (ValType type in types)
                {
                    WriteType(into, type);
                }

                return;
            case Immediate.CastType:
                {
                    ValType type = ReferenceType();
                    WriteCode(into, code + (type.Nullable ? 1 : 0));
                    into.Signed(type.HeapType);
                    return;
                }
        }

        WriteCode(into, code);
        switch (instruction.Immediate)
        {
            case Immediate.None:
                break;
            case Immediate.Label:
                into.Unsigned(Label());
                break;
            case Immediate.LabelTable:
                var labels = new List<uint> { Label() };
                while (AtIndex())
                {
                    labels.Add(Label());
                }

                // The last one is the default and is not counted.
                into.Unsigned((uint)labels.Count - 1);
                foreach (uint label in labels)
                {
                    into.Unsigned(label);
                }

                break;
            case Immediate.Function:
                into.Unsigned(Index(_functions));
                break;
            case Immediate.CallIndirect:
                uint table = OptionalIndex(_tables);
                into.Unsigned(TypeUse(null, out _, namesAllowed: false));
                into.Unsigned(table);
                break;
            case Immediate.Local:
                into.Unsigned(Index(_locals));
                break;
            case Immediate.Global:
                into.Unsigned(Index(_globals));
                break;
            case Immediate.Table:
                into.Unsigned(OptionalIndex(_tables));
                break;
            case Immediate.ZeroByte:
                into.Byte(0);
                break;
            case Immediate.Memory:
                into.Unsigned(OptionalIndex(_memories));
                break;
            case Immediate.TableCopy:
            case Immediate.MemoryCopy:
                {
                    Space space = instruction.Immediate == Immediate.TableCopy ? _tables : _memories;
                    bool given = AtIndex();
                    into.Unsigned(given ? Index(space) : 0);
                    into.Unsigned(given ? Index(space) : 0);
                    break;
                }

            case Immediate.TableInit:
            case Immediate.MemoryInit:
                {
                    bool tableInit = instruction.Immediate == Immediate.TableInit;
                    Space target = tableInit ? _tables : _memories;
                    uint to = 0;
                    if (_tokens[_at + 1] is { Kind: TokenKind.Word or TokenKind.QuotedId } next && IsIndex(next))
                    {
                        to = Index(target);
                    }

                    into.Unsigned(Index(tableInit ? _elements : _datas));
                    into.Unsigned(to);
                    _needsDataCount |= !tableInit;
                    break;
                }

            case Immediate.Element:
                into.Unsigned(Index(_elements));
                break;
            case Immediate.Data:
                into.Unsigned(Index(_datas));
                _needsDataCount = true;
                break;
            case Immediate.MemoryArgument:
                MemoryArgument(into, instruction.Align, OptionalIndex(_memories));
                break;
            case Immediate.MemoryLane:
                {
                    // "0 1" is a memory and a lane, "1" a lane.
                    Token next = _tokens[_at + 1];
                    bool memoryGiven = AtIndex() && next.Kind is TokenKind.Word or TokenKind.QuotedId
                        && (IsIndex(next) || Text(next).StartsWith("offset=") || Text(next).StartsWith("align="));
                    MemoryArgument(into, instruction.Align, memoryGiven ? Index(_memories) : 0);
                    into.Byte((int)Unsigned(byte.MaxValue));
                    break;
                }

            case Immediate.Lane:
                into.Byte((int)Unsigned(byte.MaxValue));
                break;
            case Immediate.Shuffle:
                for (int i = 0; i < 16; i++)
                {
                    into.Byte((int)Unsigned(byte.MaxValue));
                }

                break;
            case Immediate.I32:
                into.Signed((int)Integer(32));
                break;
            case Immediate.I64:
                into.Signed((long)Integer(64));
                break;
            case Immediate.F32:
                WriteLittleEndian(into, Float(32), 4);
                break;
            case Immediate.F64:
                WriteLittleEndian(into, Float(64), 8);
                break;
            case Immediate.V128:
                Vector(into);
                break;
            case Immediate.HeapType:
                into.Signed(HeapType());
                break;
            case Immediate.BranchOnCast:
                {
                    uint label = Label();
                    ValType from = ReferenceType();
                    ValType to = ReferenceType();
                    into.Byte((from.Nullable ? 1 : 0) | (to.Nullable ? 2 : 0));
                    into.Unsigned(label);
                    into.Signed(from.HeapType);
                    into.Signed(to.HeapType);
                    break;
                }

            case Immediate.Type:
                into.Unsigned(Index(_types));
                break;
            case Immediate.TypeField:
                uint owner = Index(_types);
                into.Unsigned(owner);
                Space? fields = owner < _typeInfos.Count ? _typeInfos[(int)owner].Fields : null;
                into.Unsigned(Index(fields ?? new Space("field")));
                break;
            case Immediate.ArrayFixed:
                into.Unsigned(Index(_types));
                into.Unsigned(Unsigned(uint.MaxValue));
                break;
            case Immediate.TypeData:
                into.Unsigned(Index(_types));
                into.Unsigned(Index(_datas));
                _needsDataCount = true;
                break;
            case Immediate.TypeElement:
                into.Unsigned(Index(_types));
                into.Unsigned(Index(_elements));
                break;
            case Immediate.TypeType:
                into.Unsigned(Index(_types));
                into.Unsigned(Index(_types));
                break;
            case Immediate.Tag:
                into.Unsigned(Index(_tags));
                break;
            default:
                throw Unexpected();
        }
    }

    private static void WriteLittleEndian(ByteWriter into, ulong bits, int bytes)
    {
        for (int i = 0; i < bytes; i++)
        {
            into.Byte((byte)(bits >> (8 * i)));
        }
    }

    private void Vector(ByteWriter into)
    {
        string shape = Keyword();
        (int lanes, int bits, bool isFloat) = shape switch
        {
            "i8x16" => (16, 8, false),
            "i16x8" => (8, 16, false),
            "i32x4" => (4, 32, false),
            "i64x2" => (2, 64, false),
            "f32x4" => (4, 32, true),
            "f64x2" => (2, 64, true),
            _ => throw Error("unknown vector shape"),
        };
        for (int i = 0; i < lanes; i++)
        {
            WriteLittleEndian(into, isFloat ? Float(bits) : Integer(bits), bits / 8);
        }
    }

    // "offset=n align=n", both optional (specification section "Memory Instructions").
    private void MemoryArgument(ByteWriter into, int natural, uint memory)
    {
        ulong offset = 0;
        int align = natural;
        if (Current.Kind == TokenKind.Word && Text(Current).StartsWith("offset="))
        {
            if (!Numbers.TryUnsigned(Text(Current)[7..], ulong.MaxValue, out offset))
            {
                throw Error("offset out of range");
            }

            _at++;
        }

        if (Current.Kind == TokenKind.Word && Text(Current).StartsWith("align="))
        {
            if (!Numbers.TryUnsigned(Text(Current)[6..], ulong.MaxValue, out ulong bytes) || !ulong.IsPow2(bytes))
            {
                throw Error("alignment must be a power of two");
            }

            align = System.Numerics.BitOperations.Log2(bytes);
            _at++;
        }

        // Bit 6 of the alignment field says that a memory index follows.
        into.Unsigned((uint)(align | (memory == 0 ? 0 : 0x40)));
        if (memory != 0)
        {
            into.Unsigned(memory);
        }

        into.Unsigned(offset);
    }
}

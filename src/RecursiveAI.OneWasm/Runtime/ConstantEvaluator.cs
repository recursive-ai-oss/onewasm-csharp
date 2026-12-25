using RecursiveAI.OneWasm.Binary;
using RecursiveAI.OneWasm.Types;
using RecursiveAI.OneWasm.Validation;

namespace RecursiveAI.OneWasm.Runtime;

/// <summary>Evaluates a constant expression as the decoder walks it: each value is kept at its slot.</summary>
internal struct ConstantEvaluator : IBodySink
{
    private WasmInstance _instance;
    private ulong[] _slots;
    private object?[] _references;

    /// <summary>
    /// A walker whose poll stops the instance's store, to use for all the expressions evaluated in one go.
    /// </summary>
    public static CodeWalker Walker(WasmInstance instance)
    {
        var walker = new CodeWalker(instance.Module.Data);
        walker.StopWith(instance.Store.PollPreparing, default);
        return walker;
    }

    public static WasmValue Evaluate(WasmInstance instance, ByteRange expression, WasmValueType type, CodeWalker walker)
    {
        var evaluator = new ConstantEvaluator { _instance = instance, _slots = new ulong[4], _references = new object?[4] };
        ModuleData data = instance.Module.Data;
        // A module can have millions of these, and one can be as long as the module.
        WasmStore store = instance.Store;
        store.Count(Work.ConstantExpression);
        BodyDecoder.ReadConstant(
            data, expression.Offset, expression.Offset + expression.Length, type, data.Globals.Length, ref evaluator,
            walker);
        return WasmValue.FromRaw(type, evaluator._slots[0], evaluator._slots[1], evaluator._references[0]);
    }

    public readonly void BeginBody(in BodyInfo body)
    {
    }

    public void Instruction(in InstructionInfo instruction)
    {
        int top = instruction.Top;
        WasmStore store = _instance.Store;
        switch (instruction.Opcode)
        {
            case Opcode.I32Const:
            case Opcode.I64Const:
            case Opcode.F32Const:
            case Opcode.F64Const:
                Set(top, instruction.Value);
                break;
            case Opcode.V128Const:
                Set(top, instruction.Value);
                Set(top + 1, instruction.High);
                break;
            case Opcode.GlobalGet:
                WasmGlobal global = _instance.Globals[instruction.Index];
                Set(top, global.Low);
                if (instruction.ValueType == WasmValueType.V128)
                {
                    Set(top + 1, global.High);
                }

                _references[top] = global.Reference;
                break;
            case Opcode.RefNull:
                SetReference(top, null);
                break;
            case Opcode.RefFunc:
                SetReference(top, _instance.Functions[instruction.Index]);
                break;
            case Opcode.StructNew:
                {
                    RuntimeType type = _instance.Types[instruction.Index]!;
                    int at = top - type.Definition.Layout.Slots;
                    Grow(top);
                    SetReference(at, store.NewStruct(type, _slots.AsSpan(at), _references.AsSpan(at)));
                    break;
                }

            case Opcode.StructNewDefault:
                SetReference(top, store.NewDefaultStruct(_instance.Types[instruction.Index]!));
                break;
            case Opcode.ArrayNew:
                {
                    RuntimeType type = _instance.Types[instruction.Index]!;
                    int at = top - FrameLayout.Width(type.Definition.Fields[0].Type) - 1;
                    SetReference(at, store.NewArray(type, (uint)_slots[top - 1], _slots.AsSpan(at), _references[at]));
                    break;
                }

            case Opcode.ArrayNewDefault:
                SetReference(top - 1, store.NewArray(_instance.Types[instruction.Index]!, (uint)_slots[top - 1]));
                break;
            case Opcode.ArrayNewFixed:
                {
                    RuntimeType type = _instance.Types[instruction.Index]!;
                    int count = (int)instruction.Value;
                    int at = top - (count * FrameLayout.Width(type.Definition.Fields[0].Type));
                    Grow(top);
                    SetReference(at, store.NewFixedArray(type, count, _slots.AsSpan(at), _references.AsSpan(at)));
                    break;
                }

            case Opcode.RefI31:
                SetReference(top - 1, store.NewI31((int)_slots[top - 1]));
                break;
            case Opcode.AnyConvertExtern:
            case Opcode.ExternConvertAny:
                break;
            case Opcode.I32Add:
                Set(top - 2, (uint)_slots[top - 2] + (uint)_slots[top - 1]);
                break;
            case Opcode.I32Sub:
                Set(top - 2, (uint)_slots[top - 2] - (uint)_slots[top - 1]);
                break;
            case Opcode.I32Mul:
                Set(top - 2, (uint)_slots[top - 2] * (uint)_slots[top - 1]);
                break;
            case Opcode.I64Add:
                Set(top - 2, _slots[top - 2] + _slots[top - 1]);
                break;
            case Opcode.I64Sub:
                Set(top - 2, _slots[top - 2] - _slots[top - 1]);
                break;
            case Opcode.I64Mul:
                Set(top - 2, _slots[top - 2] * _slots[top - 1]);
                break;
            default:
                throw new WasmCompileException($"Unsupported constant instruction 0x{(int)instruction.Opcode:X}.");
        }
    }

    public readonly void Block(in BlockInfo block)
    {
    }

    public readonly void Loop(in BlockInfo block)
    {
    }

    public readonly void If(in BlockInfo block)
    {
    }

    public readonly void Else(in BlockInfo block)
    {
    }

    public readonly void End(in BlockInfo block)
    {
    }

    public readonly void Branch(in BranchInfo branch)
    {
    }

    public readonly void BranchIf(int conditionSlot, in BranchInfo branch)
    {
    }

    public readonly void BranchTable(int selectorSlot, int targetCount)
    {
    }

    public readonly void BranchTableTarget(int index, in BranchInfo branch)
    {
    }

    public readonly void EndBody(int frameSlots)
    {
    }

    public readonly void Try(in BlockInfo block)
    {
    }

    public readonly void CatchClause(in CatchInfo clause)
    {
    }

    public readonly void TryTable(in BlockInfo block)
    {
    }

    public readonly void Catch(in BlockInfo block, int tagIndex, ReadOnlySpan<WasmValueType> values)
    {
    }

    public readonly void Delegate(in BlockInfo block, int targetDepth)
    {
    }

    private void Set(int slot, ulong value)
    {
        Grow(slot + 1);
        _slots[slot] = value;
    }

    private void SetReference(int slot, object? reference)
    {
        Grow(slot);
        _references[slot] = reference;
    }

    private void Grow(int slot)
    {
        if (slot >= _slots.Length)
        {
            Array.Resize(ref _slots, (slot + 1) * 2);
            Array.Resize(ref _references, _slots.Length);
        }
    }
}

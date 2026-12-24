using RecursiveAI.OneWasm.Binary;
using RecursiveAI.OneWasm.Validation;

namespace RecursiveAI.OneWasm.Runtime;

/// <summary>
/// Evaluates a constant expression as the decoder walks it: each value is kept at its slot. At most one
/// reference can be live, since no constant instruction combines two.
/// </summary>
internal struct ConstantEvaluator : IBodySink
{
    private WasmInstance _instance;
    private ulong[] _slots;
    private object? _reference;

    public static WasmValue Evaluate(WasmInstance instance, ByteRange expression, WasmValueType type)
    {
        var evaluator = new ConstantEvaluator { _instance = instance, _slots = new ulong[4] };
        BodyDecoder.DecodeConstant(instance.Module.Data, expression, type, ref evaluator);
        return WasmValue.FromRaw(type, evaluator._slots[0], evaluator._slots[1], evaluator._reference);
    }

    public readonly void BeginBody(in BodyInfo body)
    {
    }

    public void Instruction(in InstructionInfo instruction)
    {
        int top = instruction.Top;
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

                _reference = global.Reference;
                break;
            case Opcode.RefNull:
                _reference = null;
                break;
            case Opcode.RefFunc:
                _reference = _instance.Functions[instruction.Index];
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
        if (slot + 1 >= _slots.Length)
        {
            Array.Resize(ref _slots, (slot + 2) * 2);
        }

        _slots[slot] = value;
    }
}

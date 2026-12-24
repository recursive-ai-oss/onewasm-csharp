using RecursiveAI.OneWasm.Validation;

namespace RecursiveAI.OneWasm.Fuzz;

/// <summary>A sink that checks what the decoder promises about slots.</summary>
internal struct Checker : IBodySink
{
    private int _highest;

    public void BeginBody(in BodyInfo body) => _highest = body.OperandBase;

    public void Instruction(in InstructionInfo instruction) => _highest = Math.Max(_highest, instruction.Top);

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

    public readonly void Branch(in BranchInfo branch) => Check(branch);

    public readonly void BranchIf(int conditionSlot, in BranchInfo branch) => Check(branch);

    public readonly void BranchTable(int selectorSlot, int targetCount)
    {
    }

    public readonly void BranchTableTarget(int index, in BranchInfo branch) => Check(branch);

    public readonly void EndBody(int frameSlots)
    {
        if (_highest > frameSlots)
        {
            throw new InvalidOperationException($"Slot {_highest} is past the frame of {frameSlots}.");
        }
    }

    public readonly void Try(in BlockInfo block)
    {
    }

    public readonly void CatchClause(in CatchInfo clause) => Check(clause.Target);

    public readonly void TryTable(in BlockInfo block)
    {
    }

    public readonly void Catch(in BlockInfo block, int tagIndex, ReadOnlySpan<WasmValueType> values)
    {
    }

    public readonly void Delegate(in BlockInfo block, int targetDepth)
    {
    }

    private static void Check(in BranchInfo branch)
    {
        if (branch.TargetSlot > branch.SourceSlot)
        {
            throw new InvalidOperationException("A branch moves values up.");
        }
    }
}

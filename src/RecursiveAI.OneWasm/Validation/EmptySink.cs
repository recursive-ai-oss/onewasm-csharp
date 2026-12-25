namespace RecursiveAI.OneWasm.Validation;

/// <summary>The sink for validating alone.</summary>
internal struct EmptySink : IBodySink
{
    public static bool ReadsLocals => false;

    public readonly void BeginBody(in BodyInfo body)
    {
    }

    public readonly void Instruction(in InstructionInfo instruction)
    {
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
}

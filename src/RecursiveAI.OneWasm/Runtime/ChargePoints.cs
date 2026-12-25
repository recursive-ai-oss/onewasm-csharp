using RecursiveAI.OneWasm.Binary;
using RecursiveAI.OneWasm.Validation;

namespace RecursiveAI.OneWasm.Runtime;

/// <summary>A sink that can emit a charge of one unit of work where the decoder stands.</summary>
internal interface IChargedSink : IBodySink
{
    void Charge();
}

/// <summary>
/// Passes a body on to a sink and puts charges into long stretches of code, so that no path runs much further
/// than <see cref="Work.Stretch"/> without paying: calls and loop turns alone would let one unit take any
/// time. It follows the paths, not the text, so that a large switch pays for the case it runs and no more. Both
/// tiers build their code through this, and so charge the same work at the same places.
/// </summary>
internal struct ChargePoints<TSink>(TSink sink) : IBodySink
    where TSink : struct, IChargedSink
{
    // A loop entered with more than this behind it pays first, so that a short loop has no charge of its own.
    private const int BeforeLoop = Work.Stretch / 4;

    public TSink Sink = sink;

    // The most any path to here has run since it last paid.
    private int _run;

    // For each open block: the most run by the branches to its end, and by an if's untaken arm.
    private int[] _ends = [];
    private int[] _elses = [];

    public void BeginBody(in BodyInfo body)
    {
        _ends = new int[16];
        _elses = new int[16];
        Sink.BeginBody(body);
    }

    public void Instruction(in InstructionInfo instruction)
    {
        Opcode opcode = instruction.Opcode;
        Pay(Cost(opcode));
        Sink.Instruction(instruction);

        // The callee pays a unit on the way in, which covers what follows the call too.
        if (opcode is Opcode.Call or Opcode.CallIndirect or Opcode.CallRef)
        {
            _run = 0;
        }
    }

    public void Block(in BlockInfo block)
    {
        Open(block.Depth);
        Sink.Block(block);
    }

    public void Loop(in BlockInfo block)
    {
        if (_run >= BeforeLoop)
        {
            Sink.Charge();
            _run = 0;
        }

        Open(block.Depth);
        Sink.Loop(block);
    }

    public void If(in BlockInfo block)
    {
        Pay(1);
        Open(block.Depth);
        _elses[block.Depth] = _run;
        Sink.If(block);
    }

    public void Else(in BlockInfo block)
    {
        if (block.FallsThrough)
        {
            _ends[block.Depth] = Math.Max(_ends[block.Depth], _run);
        }

        _run = _elses[block.Depth];
        _elses[block.Depth] = 0;
        Sink.Else(block);
    }

    public void End(in BlockInfo block)
    {
        Sink.End(block);
        Join(block);
    }

    public void Branch(in BranchInfo branch)
    {
        Pay(1);
        Jump(branch);
        Sink.Branch(branch);
    }

    public void BranchIf(int conditionSlot, in BranchInfo branch)
    {
        Pay(1);
        Jump(branch);
        Sink.BranchIf(conditionSlot, branch);
    }

    public void BranchTable(int selectorSlot, int targetCount)
    {
        Pay(1);
        Sink.BranchTable(selectorSlot, targetCount);
    }

    // Nothing may be put between a table and its targets.
    public void BranchTableTarget(int index, in BranchInfo branch)
    {
        Jump(branch);
        Sink.BranchTableTarget(index, branch);
    }

    public void EndBody(int frameSlots) => Sink.EndBody(frameSlots);

    public void Try(in BlockInfo block)
    {
        Open(block.Depth);
        Sink.Try(block);
    }

    // A clause is reached through the search for a handler, which pays.
    public void CatchClause(in CatchInfo clause) => Sink.CatchClause(clause);

    public void TryTable(in BlockInfo block)
    {
        Open(block.Depth);
        Sink.TryTable(block);
    }

    public void Catch(in BlockInfo block, int tagIndex, ReadOnlySpan<WasmValueType> values)
    {
        if (block.FallsThrough)
        {
            _ends[block.Depth] = Math.Max(_ends[block.Depth], _run);
        }

        _run = 0;
        Sink.Catch(block, tagIndex, values);
    }

    public void Delegate(in BlockInfo block, int targetDepth)
    {
        Sink.Delegate(block, targetDepth);
        Join(block);
    }

    // What an instruction adds to a stretch: more for those that can take much longer than an addition.
    private static int Cost(Opcode opcode) => opcode switch
    {
        > (Opcode)0xFF => 4,
        >= Opcode.I32Load and <= Opcode.I64Load32U => 4,
        >= Opcode.I32DivS and <= Opcode.I32RemU => 4,
        >= Opcode.I64DivS and <= Opcode.I64RemU => 4,
        Opcode.MemoryGrow => 4,
        _ => 1,
    };

    private void Pay(int cost)
    {
        if (_run >= Work.Stretch)
        {
            Sink.Charge();
            _run = 0;
        }

        _run += cost;
    }

    private void Open(int depth)
    {
        if (depth >= _ends.Length)
        {
            Array.Resize(ref _ends, depth * 2);
            Array.Resize(ref _elses, depth * 2);
        }

        _ends[depth] = 0;
        _elses[depth] = 0;
    }

    // A branch to a loop pays a unit where it is taken; any other carries its stretch to the block's end, with
    // what moving its values costs.
    private void Jump(in BranchInfo branch)
    {
        if (branch.Depth != 0 && branch.TargetKind != LabelKind.Loop)
        {
            int moved = branch.SourceSlot == branch.TargetSlot ? 0 : branch.Values.Length / 8;
            _ends[branch.Depth] = Math.Max(_ends[branch.Depth], _run + moved);
        }
    }

    private void Join(in BlockInfo block)
    {
        int fallen = block.FallsThrough ? _run : 0;
        _run = block.Depth == 0 || block.Kind == LabelKind.Loop
            ? fallen
            : Math.Max(fallen, Math.Max(_ends[block.Depth], _elses[block.Depth]));
    }
}

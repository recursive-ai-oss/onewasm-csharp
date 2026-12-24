using RecursiveAI.OneWasm.Validation;

namespace RecursiveAI.OneWasm.Runtime.Interpreter;

// Exception handling: no instructions of its own besides the throws, only the table of who catches what.
internal partial struct Translator
{
    public void Try(in BlockInfo block)
    {
        Flush();
        PushLabel(block.Depth, default);
        EnterRegion(block.Depth, _handlers ??= new Handlers());
    }

    public void CatchClause(in CatchInfo clause)
    {
        Handlers handlers = _handlers ??= new Handlers();
        BranchInfo target = clause.Target;
        handlers.Waiting.Add((
            new Clause
            {
                Tag = clause.TagIndex,
                // A return takes its results from the first slots, so they go straight there.
                Slot = target.Depth == 0 ? 0 : target.TargetSlot,
                PushesException = clause.KeepsException,
                Next = -1,
            },
            target.Depth,
            target.TargetKind));
    }

    public void TryTable(in BlockInfo block)
    {
        Flush();
        PushLabel(block.Depth, default);
        Handlers handlers = _handlers ??= new Handlers();
        int region = EnterRegion(block.Depth, handlers);
        foreach ((Clause clause, int depth, LabelKind kind) in handlers.Waiting)
        {
            int added = handlers.Add(region, clause);

            // Clauses name labels outside the try_table, which pushing its own has left alone.
            ref Label label = ref _labels[depth];
            Clause stored = handlers.Clauses[added];
            if (kind == LabelKind.Loop)
            {
                stored.Target = label.LoopStart;
            }
            else
            {
                stored.Target = label.PatchClause - 1;
                label.PatchClause = added + 1;
            }

            handlers.Clauses[added] = stored;
        }

        handlers.Waiting.Clear();
    }

    public void Catch(in BlockInfo block, int tagIndex, ReadOnlySpan<WasmValueType> values)
    {
        ref Label label = ref _labels[block.Depth];
        if (block.FallsThrough)
        {
            Flush();
            label.PatchHead = Emit(Op.Jump, 0, 0, label.PatchHead);
        }

        _pendingCount = 0;
        _barrier = _count;
        LeaveRegion(block.Depth);
        label.Clause = 1 + _handlers!.Add(
            label.TryRegion, new Clause { Tag = tagIndex, Target = _count, Slot = block.BaseSlot, Next = -1 });
    }

    public void Delegate(in BlockInfo block, int targetDepth)
    {
        if (block.FallsThrough)
        {
            Flush();
        }

        _pendingCount = 0;
        ref Label label = ref _labels[block.Depth];
        LeaveRegion(block.Depth);
        _handlers!.Regions[label.TryRegion] = _handlers.Regions[label.TryRegion] with { Parent = _labels[targetDepth].Region };
        Patch(label.PatchHead, _count);
        PatchClauses(label.PatchClause, _count);
        _barrier = _count;
    }

    private void Rethrow(int depth)
    {
        Clause clause = _handlers!.Clauses[_labels[depth].Clause - 1];
        clause.KeptDepth = depth;
        _handlers.Clauses[_labels[depth].Clause - 1] = clause;
        Emit(Op.Rethrow, depth, 0, 0);
        _pendingCount = 0;
    }

    private int EnterRegion(int depth, Handlers handlers)
    {
        ref Label label = ref _labels[depth];
        label.OuterRegion = _region;
        int region = handlers.Regions.Count;
        handlers.Regions.Add(new Region(_region, -1, -1));
        _region = label.TryRegion = label.Region = region;
        handlers.Mark(_count, region);
        _barrier = _count;
        return region;
    }

    // Ends the body of a try; harmless when it has ended already.
    private void LeaveRegion(int depth)
    {
        ref Label label = ref _labels[depth];
        _region = label.Region = label.OuterRegion;
        _handlers!.Mark(_count, _region);
    }

    // Clauses waiting for a block's end are linked through their targets, as jumps are.
    private readonly void PatchClauses(int head, int target)
    {
        while (head > 0)
        {
            Clause clause = _handlers!.Clauses[head - 1];
            int next = clause.Target + 1;
            clause.Target = target;
            _handlers.Clauses[head - 1] = clause;
            head = next;
        }
    }

    private sealed class Handlers
    {
        public readonly List<(int Pc, int Region)> Starts = [];
        public readonly List<Region> Regions = [];
        public readonly List<Clause> Clauses = [];
        public readonly List<(Clause Clause, int Depth, LabelKind Kind)> Waiting = [];

        public void Mark(int pc, int region)
        {
            if (Starts.Count != 0 && Starts[^1].Pc == pc)
            {
                Starts[^1] = (pc, region);
            }
            else
            {
                Starts.Add((pc, region));
            }
        }

        public int Add(int region, Clause clause)
        {
            int added = Clauses.Count;
            Clauses.Add(clause);
            Region owner = Regions[region];
            if (owner.LastClause < 0)
            {
                Regions[region] = owner with { FirstClause = added, LastClause = added };
            }
            else
            {
                Clause last = Clauses[owner.LastClause];
                last.Next = added;
                Clauses[owner.LastClause] = last;
                Regions[region] = owner with { LastClause = added };
            }

            return added;
        }

        public HandlerTable ToTable() => new() { Starts = [.. Starts], Regions = [.. Regions], Clauses = [.. Clauses] };
    }
}

using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Emit;
using RecursiveAI.OneWasm.Binary;
using RecursiveAI.OneWasm.Validation;

namespace RecursiveAI.OneWasm.Runtime.Compiled;

// Exception handling (specification section "Exception Handling"). No .NET exception travels between compiled
// frames of a module that has tags: a throw notes what it raises in the store, and a function returns as usual
// for its caller to look at that note after the call. So a throw allocates nothing and costs about what it does
// in the interpreter, a trap passes every handler by itself, and a call that raises nothing pays one test.
// A module without tags gets no tests: there an exception of an imported function's passes as a .NET one.
internal sealed partial class IlCompiler
{
    private static readonly FieldInfo Raised = typeof(WasmStore).GetField("_raisedTag", Members)!;

    private readonly bool _raises;
    private readonly List<Region> _regions = [];
    private readonly List<Clause> _waiting = [];

    // Where what is raised by the instruction being translated is looked for.
    private Region _region = null!;

    private Region NewRegion(Region? outer)
    {
        var region = new Region(_il.DefineLabel(), _il.DefineLabel()) { Outer = outer };
        _regions.Add(region);
        return region;
    }

    // After a call: whether the callee returned because something was raised in it.
    private void CheckRaised()
    {
        if (_raises)
        {
            LoadStore();
            _il.Emit(OpCodes.Ldfld, Raised);
            _il.Emit(OpCodes.Brtrue, _region.Popped);
            _region.IsPopped = true;
        }
    }

    // After a throw of this function's own.
    private void Search()
    {
        _il.Emit(OpCodes.Br, _region.Entry);
        _region.IsEntered = true;
    }

    private void RequireTags()
    {
        if (!_raises)
        {
            throw new LeftInterpretedException();
        }
    }

    private void Throw(int tag, int slot)
    {
        RequireTags();
        ImmutableArray<WasmValueType> types = _module.Types[_module.Tags[tag]].Function!.Parameters;
        Require(types.AsSpan());
        for (int i = 0, at = slot; i < types.Length; at += FrameLayout.Width(types[i++]))
        {
            WriteSlot(at, types[i], Operand(at, types[i]));
        }

        LoadStore();
        LoadInstance();
        Int(tag);
        LoadFrame();
        Int(slot);
        _il.Emit(OpCodes.Add);
        CallStore("ThrowCompiled");
        Search();
    }

    private void ThrowReference(LocalBuilder exception)
    {
        RequireTags();
        LoadStore();
        _il.Emit(OpCodes.Ldloc, exception);
        CallStore("ThrowRefCompiled");
        Search();
    }

    private void Rethrow(int depth)
    {
        Handler handler = _blocks[depth].Handler!;
        handler.Rethrown = true;
        ThrowReference(handler.Kept ??= _il.DeclareLocal(typeof(object)));
    }

    private void BeginTry(in BlockInfo info)
    {
        RequireTags();
        Require(info.Parameters);
        Require(info.Results);
        Region outer = _region;
        _region = NewRegion(outer);
        SetBlock(info.Depth, new Block { Label = _il.DefineLabel(), Inside = _region, Outer = outer, Own = _region });
    }

    private void CatchClause(in CatchInfo clause)
    {
        RequireTags();
        Require(clause.Target.Values);
        _waiting.Add(new Clause
        {
            Tag = clause.TagIndex,
            Depth = clause.Target.Depth,
            Slot = clause.Target.Depth == 0 ? 0 : clause.Target.TargetSlot,
            Types = clause.Target.Values.ToArray(),
            PushesException = clause.KeepsException,
        });
    }

    private void BeginTryTable(in BlockInfo info)
    {
        BeginTry(info);
        foreach (Clause clause in _waiting)
        {
            // Labels outside the try_table; a loop's is its header, which is reached without counting a turn.
            clause.Handler = _blocks[clause.Depth].Label;
            _region.Clauses.Add(clause);
        }

        _waiting.Clear();
    }

    private void Catch(in BlockInfo info, int tag, ReadOnlySpan<WasmValueType> values)
    {
        Require(values);
        ref Block block = ref _blocks[info.Depth];
        if (info.FallsThrough)
        {
            _il.Emit(OpCodes.Br, block.Label);
        }

        _region = block.Inside = block.Outer!;
        var clause = new Clause
        {
            Tag = tag,
            Depth = info.Depth,
            Slot = info.BaseSlot,
            Types = values.ToArray(),
            Handler = _il.DefineLabel(),
            Arm = new Handler(),
        };
        block.Own!.Clauses.Add(clause);
        block.Handler = clause.Arm;
        _il.MarkLabel(clause.Handler);
        SetTypes(info.BaseSlot, values);
    }

    private void Delegate(in BlockInfo info, int targetDepth)
    {
        Block block = _blocks[info.Depth];
        block.Own!.Outer = _blocks[targetDepth].Inside;
        _region = block.Outer!;
        _il.MarkLabel(block.Label);
        SetTypes(info.BaseSlot, info.Results);
    }

    // A loop entry inside a handler with a rethrow finds what the interpreter's handler kept.
    private void LoadKept(int depth)
    {
        for (int i = 1; i < depth; i++)
        {
            if (_blocks[i].Handler is { } handler)
            {
                CheckSize();
                LoadStore();
                Int(i);
                CallStore("CaughtAt");
                _il.Emit(OpCodes.Stloc, handler.Kept ??= _il.DeclareLocal(typeof(object)));
            }
        }
    }

    // Each region's search, after the body: its clauses in order, then the region around it, and past the
    // function's own the return to the caller. What a region counts is what the interpreter's walk counts.
    private void EmitSearches()
    {
        // Inner regions were made later than the ones they lead to, so what is used is known when it is emitted.
        for (int r = _regions.Count - 1; r >= 0; r--)
        {
            Region region = _regions[r];
            if (region.IsPopped)
            {
                _il.MarkLabel(region.Popped);
                LoadStore();
                CallStore("SearchStep");
                _il.Emit(OpCodes.Br, region.Entry);
            }
            else if (!region.IsEntered)
            {
                continue;
            }

            _il.MarkLabel(region.Entry);
            if (region.Outer is null)
            {
                LeaveRaised();
                continue;
            }

            LoadStore();
            CallStore("SearchStep");
            foreach (Clause clause in region.Clauses)
            {
                CheckSize();
                EmitClause(clause);
            }

            _il.Emit(OpCodes.Br, region.Outer.Entry);
            region.Outer.IsEntered = true;
        }
    }

    // Returns with nothing to the caller, which looks at what was raised. A direct method does so where it
    // leaves otherwise.
    private void LeaveRaised()
    {
        if (_delegateType is null)
        {
            _il.Emit(OpCodes.Ret);
            return;
        }

        if (_result != typeof(void))
        {
            _zero ??= _il.DeclareLocal(_result);
            _il.Emit(OpCodes.Ldloc, _zero);
            _il.Emit(OpCodes.Stloc, _returned ??= _il.DeclareLocal(_result));
        }

        _il.Emit(OpCodes.Br, _exit ??= _il.DefineLabel());
    }

    private void EmitClause(Clause clause)
    {
        Label next = _il.DefineLabel();
        LoadStore();
        LoadInstance();
        Int(clause.Tag);
        CallStore("Catches");
        _il.Emit(OpCodes.Brfalse, next);

        bool rethrown = clause.Arm is { Rethrown: true };
        LoadStore();
        Int(clause.Tag);
        Int(clause.PushesException ? 1 : 0);
        Int(rethrown ? 1 : 0);
        LoadFrame();
        Int(clause.Slot);
        _il.Emit(OpCodes.Add);
        CallStore("Land");
        if (rethrown)
        {
            _il.Emit(OpCodes.Stloc, clause.Arm!.Kept!);
        }
        else
        {
            _il.Emit(OpCodes.Pop);
        }

        for (int i = 0, at = clause.Slot; i < clause.Types.Length; at += FrameLayout.Width(clause.Types[i++]))
        {
            ReadSlot(at, clause.Types[i]);
            _il.Emit(OpCodes.Stloc, Operand(at, clause.Types[i]));
        }

        // Depth 0 with a label of its own is a catch handler's; without one, a clause that returns.
        if (clause.Depth == 0)
        {
            Return(clause.Slot, clause.Types);
        }
        else
        {
            _il.Emit(OpCodes.Br, clause.Handler);
        }

        _il.MarkLabel(next);
    }

    private sealed class Region(Label entry, Label popped)
    {
        /// <summary>The search for what this function threw here.</summary>
        public Label Entry { get; } = entry;

        /// <summary>The search for what a callee raised, which costs a step more: leaving its frame.</summary>
        public Label Popped { get; } = popped;

        public bool IsEntered { get; set; }

        public bool IsPopped { get; set; }

        /// <summary>Where the search goes on; null for the function's own, which returns to the caller.</summary>
        public Region? Outer { get; set; }

        public List<Clause> Clauses { get; } = [];
    }

    private sealed class Clause
    {
        public required int Tag { get; init; }

        /// <summary>The depth of the block it is a handler of, or that it branches to.</summary>
        public required int Depth { get; init; }

        public required int Slot { get; init; }

        public required WasmValueType[] Types { get; init; }

        public bool PushesException { get; init; }

        public Label Handler { get; set; }

        /// <summary>For a <c>catch</c>, its handler.</summary>
        public Handler? Arm { get; init; }
    }

    // A catch handler, which may rethrow what it caught.
    private sealed class Handler
    {
        public LocalBuilder? Kept { get; set; }

        public bool Rethrown { get; set; }
    }
}

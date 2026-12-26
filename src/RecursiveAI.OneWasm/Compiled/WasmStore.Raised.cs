using System.Runtime.CompilerServices;
using RecursiveAI.OneWasm.Runtime;
using RecursiveAI.OneWasm.Runtime.Interpreter;

namespace RecursiveAI.OneWasm;

/// <content>
/// What has been raised and not yet caught, on its way to the frame that looks for a handler: from compiled code
/// to its caller, and between the two tiers. The interpreter's frames do not need it among themselves.
/// </content>
public sealed partial class WasmStore
{
    // Null when nothing is raised. Compiled code of a module with tags tests it after every call.
    private WasmTag? _raisedTag;

    // The exception object if there is one; else the values are in the stack slots from _raisedSource, where the
    // throw had them. Nothing writes the stack until a handler has taken them.
    private WasmThrownException? _raised;
    private int _raisedSource;

    // Steps of the search not yet counted. Whoever takes this over from a callee adds one for leaving its frame.
    private long _raisedSteps;

    // The steps are those of frames already left, hundreds or thousands at once after compiled code. They are
    // counted one by one, as the interpreter's walk counts them, so that a long search is charged and checked at the
    // same places in both tiers.
    private void SetRaised(WasmThrownException thrown, long steps)
    {
        _raisedTag = thrown.Tag;
        _raised = thrown;
        _raisedSteps = 0;
        for (long i = 0; i < steps; i++)
        {
            CountSearchStep(ref _raisedSteps);
        }
    }

    // An exception on its way through compiled code of modules without tags, as a .NET one, with the steps not yet
    // counted. Whatever takes it up again counts them together with the frames left on the way: the interpreter walks
    // all those frames in one search, and a charge cut in two would move checkpoints.
    private WasmThrownException? _passing;
    private long _passingSteps;

    private void PassRaised()
    {
        WasmThrownException thrown = _raised ?? Materialize(_raisedTag!, _raisedSource);
        _passing = thrown;
        _passingSteps = _raisedSteps;
        ClearRaised();
        throw thrown;
    }

    private long TakePassed(WasmThrownException thrown)
    {
        long steps = thrown == _passing ? _passingSteps : 0;
        _passing = null;
        return steps;
    }

    private void SetRaised(WasmTag tag, WasmThrownException? thrown, int source, long steps)
    {
        _raisedTag = tag;
        _raised = thrown;
        _raisedSource = source;
        _raisedSteps = steps;
    }

    private void ClearRaised()
    {
        _raisedTag = null;
        _raised = null;
    }

    // Ends the search as a .NET exception: for the host, and for compiled code that does not test for one.
    private void ThrowRaised()
    {
        WasmThrownException thrown = _raised ?? Materialize(_raisedTag!, _raisedSource);
        long steps = _raisedSteps;
        ClearRaised();
        Count(steps);
        throw thrown;
    }

    // A call from compiled code that does not go to a direct method.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void CallSlow(WasmFunction callee, WasmInstance caller, int fp)
    {
        if (caller.Module.Data.Tags.Length != 0)
        {
            CallCatching(callee, caller, fp);
            return;
        }

        Dispatch(callee, caller, fp);
        if (_raisedTag is not null)
        {
            PassRaised();
        }
    }

    // Apart, so that the other keeps its small frame, of which recursion has many.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void CallCatching(WasmFunction callee, WasmInstance caller, int fp)
    {
        int depth = _depth;
        int stack = _hostStack;
        try
        {
            Dispatch(callee, caller, fp);
        }
        // From the host, or through compiled code of a module without tags.
        catch (WasmThrownException thrown) when (thrown.Tag.Store == this)
        {
            int left = _depth - depth;
            _depth = depth;
            _hostStack = stack;
            Settle(stack);
            DropTrace(thrown);
            SetRaised(thrown, left + TakePassed(thrown));
        }
    }

    // What follows is called by compiled code.

    private void ThrowCompiled(WasmInstance instance, int tag, int source)
    {
        WasmTag raised = instance.Tags[tag];

        // As the interpreter charges a throw: for the values it moves, wherever they end up.
        Count(Work.ForBytes(32L * raised.TagType.Parameters.Length));
        SetRaised(raised, null, source, 1);
    }

    private void ThrowRefCompiled(object? exception)
    {
        if (exception is not WasmThrownException thrown)
        {
            Traps.Throw(WasmTrapKind.NullReference);
            return;
        }

        SetRaised(thrown, 1);
    }

    private void SearchStep() => CountSearchStep(ref _raisedSteps);

    private bool Catches(WasmInstance instance, int tag)
    {
        SearchStep();
        return tag < 0 || instance.Tags[tag] == _raisedTag;
    }

    // A handler takes what was raised: its values, and if asked the exception, go to the slots from slot. The
    // exception of a handler with a rethrow, whose block depth is kept, is kept as the interpreter keeps it: a call
    // that pauses is charged for what is kept, whichever tier kept it.
    private void Land(int tag, int pushes, int kept, int slot)
    {
        var clause = new Clause { Tag = tag, PushesException = pushes != 0 };
        WasmTag raised = _raisedTag!;
        WasmThrownException? thrown = _raised;
        long steps = _raisedSteps;
        ClearRaised();
        thrown = Deliver(in clause, slot, raised, _raisedSource, thrown, kept != 0);
        if (kept != 0)
        {
            Keep(kept, thrown!);
        }

        Count(steps);
    }
}

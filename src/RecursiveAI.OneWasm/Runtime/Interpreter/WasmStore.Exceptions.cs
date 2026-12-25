using RecursiveAI.OneWasm.Runtime;
using RecursiveAI.OneWasm.Runtime.Interpreter;

namespace RecursiveAI.OneWasm;

/// <content>
/// Throwing and unwinding (specification section "Exception Handling"). Between WebAssembly frames this walks
/// the interpreter's own frames, and hands what is raised to and from compiled code in the store; a .NET
/// exception is used only to pass through the host and compiled code of modules without tags.
/// </content>
public sealed partial class WasmStore
{
    // What handlers with a rethrow have caught, ordered by the frame's call depth and then the handler's block
    // depth. Entries of frames and handlers that have ended are dropped when the next one is looked for.
    private (int Call, int Block, WasmThrownException Exception)[] _caught = [];
    private int _caughtCount;
    private Charge? _caughtCharge;

    // False when the host threw one of this store's exceptions, which is then raised.
    private bool TryCallHost(WasmFunction function, int fp, WasmInstance caller)
    {
        try
        {
            CallHost(function, fp, caller);
            return true;
        }
        // Another store's exception is not one of ours to catch: its tag and values belong there. It passes
        // through like any other exception of the host's.
        catch (WasmThrownException thrown) when (thrown.Tag.Store == this)
        {
            // No frame of WebAssembly's has been left.
            SetRaised(thrown, 0);
            return false;
        }
    }

    private void MoveArguments(WasmFunctionType type, int from, int to)
    {
        int width = FrameLayout.Width(type.Parameters.AsSpan());
        _stack.AsSpan(from, width).CopyTo(_stack.AsSpan(to));
        Array.Copy(_references, from, _references, to, width);
    }

    // Finds the handler of what the instruction before pc raises: a throw, or a call that left something raised
    // (`pending`), from the host or from compiled code. Gives the frame to go on in. When no handler up to the
    // frames Run began with matches, it stays raised for Run's caller and the frame given has no code.
    private Frame Raise(WasmInstance instance, Instruction[] code, int pc, int fp, int baseFrames, bool pending)
    {
        WasmTag tag;
        WasmThrownException? thrown = null;
        int source = 0;

        // What the search costs, charged as it goes: clauses times frames is far more than a call may do unseen.
        // A stop thrown from here leaves frames half unwound, which the entry from the host puts back.
        long steps = 1;
        if (pending)
        {
            tag = _raisedTag!;
            thrown = _raised;
            source = _raisedSource;
            steps = _raisedSteps;
            ClearRaised();

            // The frame it was raised in has been left.
            CountSearchStep(ref steps);
        }
        else
        {
            ref readonly Instruction raising = ref code[pc - 1];
            if (raising.Op == Op.Throw)
            {
                tag = instance.Tags[raising.B];
                source = fp + raising.A;

                // The values move to the handler, or into an exception. Charged here rather than where that object
                // is made, which does not happen at the same throws in every way of running code.
                Count(Work.ForBytes(32L * tag.TagType.Parameters.Length));
            }
            else
            {
                thrown = raising.Op == Op.Rethrow
                    ? Caught(raising.A)
                    : _references[fp + raising.A] as WasmThrownException;
                if (thrown is null)
                {
                    Traps.Throw(WasmTrapKind.NullReference);
                }

                tag = thrown!.Tag;
            }
        }

        while (true)
        {
            if (HandlerTable.OfCode.TryGetValue(code, out HandlerTable? table))
            {
                for (int region = table.Find(pc - 1); region >= 0; region = table.Regions[region].Parent)
                {
                    CountSearchStep(ref steps);
                    for (int at = table.Regions[region].FirstClause; at >= 0; at = table.Clauses[at].Next)
                    {
                        CountSearchStep(ref steps);
                        ref readonly Clause clause = ref table.Clauses[at];
                        if (clause.Tag < 0 || instance.Tags[clause.Tag] == tag)
                        {
                            WasmThrownException? delivered =
                                Deliver(in clause, fp + clause.Slot, tag, source, thrown, clause.KeptDepth != 0);
                            if (clause.KeptDepth != 0)
                            {
                                Keep(clause.KeptDepth, delivered!);
                            }

                            Count(steps);
                            return new Frame { Instance = instance, Code = code, Pc = clause.Target, Base = fp };
                        }
                    }
                }
            }

            _depth--;
            if (_frameCount == baseFrames)
            {
                break;
            }

            ref Frame frame = ref _frames[--_frameCount];
            instance = frame.Instance;
            code = frame.Code;
            pc = frame.Pc;
            fp = frame.Base;
            CountSearchStep(ref steps);
        }

        SetRaised(tag, thrown, source, steps);
        return default;
    }

    private void CountSearchStep(ref long steps)
    {
        if (++steps == Work.SearchSteps)
        {
            steps = 0;
            Count(Work.SearchSteps);
        }
    }

    // Puts the values, and if asked the exception, where the handler expects them. An exception object is made
    // only if the handler can hold on to it, so that throwing and catching by tag allocates nothing.
    private WasmThrownException? Deliver(
        in Clause clause, int slot, WasmTag tag, int source, WasmThrownException? thrown, bool kept)
    {
        int width = FrameLayout.Width(tag.TagType.Parameters.AsSpan());
        if (clause.Tag < 0)
        {
            width = 0;
        }

        if (clause.PushesException || kept)
        {
            thrown ??= Materialize(tag, source);
            thrown.Keep(this);
        }

        if (width != 0)
        {
            if (thrown is null)
            {
                _stack.AsSpan(source, width).CopyTo(_stack.AsSpan(slot));
                Array.Copy(_references, source, _references, slot, width);
            }
            else
            {
                int at = slot;
                foreach (WasmValue value in thrown.ValueSpan)
                {
                    WriteValue(at, value);
                    at += FrameLayout.Width(value.Type);
                }
            }
        }

        // The search paid for finding the handler; a large payload costs by its size on top.
        Count(Work.ForSlots(width));
        if (clause.PushesException)
        {
            _references[slot + width] = thrown;
        }

        return thrown;
    }

    private WasmThrownException Materialize(WasmTag tag, int source)
    {
        var types = tag.TagType.Parameters;
        var values = new WasmValue[types.Length];
        for (int i = 0; i < values.Length; i++)
        {
            values[i] = ReadValue(source, types[i]);
            source += FrameLayout.Width(types[i]);
        }

        var exception = new WasmThrownException(tag, values);
        exception.Retain(this);
        return exception;
    }

    private void Keep(int block, WasmThrownException exception)
    {
        while (_caughtCount != 0 && _caught[_caughtCount - 1] is var top
            && (top.Call > _depth || (top.Call == _depth && top.Block >= block)))
        {
            _caught[--_caughtCount] = default;
        }

        if (_caughtCount == _caught.Length)
        {
            int size = Math.Max(4, _caughtCount * 2);
            // Not for a meter: only the interpreter need keep this list.
            (_caughtCharge ??= new Charge(_account)).Grow((size - _caughtCount) * 24L, metered: false);
            Array.Resize(ref _caught, size);
        }

        _caught[_caughtCount++] = (_depth, block, exception);
    }

    private WasmThrownException Caught(int block)
    {
        while (_caught[_caughtCount - 1] is var top && (top.Call > _depth || (top.Call == _depth && top.Block > block)))
        {
            _caught[--_caughtCount] = default;
        }

        return _caught[_caughtCount - 1].Exception;
    }
}

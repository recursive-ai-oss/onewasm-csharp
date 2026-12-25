using System.Runtime.CompilerServices;
using RecursiveAI.OneWasm.Runtime;
using RecursiveAI.OneWasm.Runtime.Compiled;
using RecursiveAI.OneWasm.Runtime.Interpreter;

namespace RecursiveAI.OneWasm;

/// <content>
/// Calls that can pause in a host function and go on later (the JavaScript Promise Integration proposal). Only
/// interpreted frames can be taken off the store and put back, so under a pausable call a function runs compiled
/// only if nothing it calls can pause (see <see cref="PauseAnalysis"/>). A call the host makes meanwhile is an
/// ordinary one.
/// </content>
public sealed partial class WasmStore
{
    // What a paused call costs besides its slots and frames: its own objects and what the host keeps to resume it.
    private const int PausedCallBytes = 1024;

    // Whether the frames now running may pause: true from a pausable call of the host's down to the next call the
    // host makes. Then the call depth it began at.
    private bool _suspendable;
    private int _suspendDepth;

    // What the host function now returning asked to wait for, and the call that was just paused for it.
    private object? _awaited;
    private PausedCall? _paused;

    // What resumed calls were charged, for later pauses to use before a meter is told of more.
    private long _resumedBytes;

    /// <summary>Whether the host function now running was called straight from frames that can pause.</summary>
    internal bool CanSuspend => _suspendable;

    /// <summary>
    /// Pauses the calls that led to the running host function once it returns; only when <see cref="CanSuspend"/>,
    /// from a function with <see cref="WasmFunction.Suspends"/>, and as the last thing it does. Its results are given to <see cref="Resume"/>.
    /// </summary>
    internal void Suspend(object awaited) => _awaited = awaited;

    /// <summary>
    /// Goes on with a paused call: <paramref name="values"/> are the results of the host function it paused in, or
    /// <paramref name="thrown"/> is raised in its place. Returns the call if it pauses again; else fills
    /// <paramref name="results"/>. A paused call can be resumed once.
    /// </summary>
    internal PausedCall? Resume(
        PausedCall paused, ReadOnlySpan<WasmValue> values, WasmThrownException? thrown, Span<WasmValue> results)
    {
        if (paused.Stack is not { } stack)
        {
            throw new InvalidOperationException("The call was already resumed.");
        }

        IReadOnlyList<WasmValueType> types = paused.Import.FunctionType.Results;
        if (thrown is null)
        {
            if (values.Length != types.Count)
            {
                throw new ArgumentException($"The function returns {types.Count} results.", nameof(values));
            }

            for (int i = 0; i < values.Length; i++)
            {
                CheckValue(values[i], types[i], nameof(values));
            }
        }

        ThrowIfTerminated();
        EnsureHostStack();
        HostEntry entry = BeginHostEntry(suspendable: true);
        try
        {
            int top = entry.Top;
            int baseFrames = entry.Frames;
            Count(MoveCost(stack.Length, paused.Frames!.Length, paused.Caught!.Length));
            if (paused.Depth > _maxCallDepth - _depth)
            {
                Traps.Limit(WasmLimitKind.CallDepth, "The call stack is exhausted.");
            }

            Reserve((long)top + paused.Extent);
            stack.CopyTo(_stack.AsSpan(top));
            paused.References!.CopyTo(_references.AsSpan(top));
            foreach (Frame frame in paused.Frames!)
            {
                PushFrame(frame.Instance, frame.Code, frame.Pc, top + frame.Base);
            }

            RestoreCaught(paused.Caught!);
            _depth += paused.Depth;
            _resumedBytes += paused.Size;
            paused.Release();

            if (thrown is null)
            {
                int slot = top + paused.Slot;
                foreach (WasmValue value in values)
                {
                    WriteValue(slot, value);
                    slot += FrameLayout.Width(value.Type);
                }
            }

            // As from a call that did not pause: another store's exception is not one to catch here.
            if (thrown is not null && thrown.Tag.Store != this)
            {
                throw thrown;
            }

            if (_frameCount == baseFrames)
            {
                // The host called the function it paused in, with no frames of WebAssembly between.
                if (thrown is not null)
                {
                    throw thrown;
                }
            }
            else
            {
                Frame current = _frames[--_frameCount];
                if (thrown is not null)
                {
                    // Raised as by a host function that threw where the call paused. After a tail call the frame that
                    // made it is gone, and no instruction is at -1.
                    SetRaised(thrown, 0);
                    current = Raise(
                        current.Instance, current.Code, paused.Tail ? 0 : current.Pc, current.Base, baseFrames, pending: true);
                    if (current.Code is not null)
                    {
                        Run(current.Instance, current.Code, current.Pc, current.Base, baseFrames);
                    }
                }
                else if (!paused.Tail)
                {
                    Run(current.Instance, current.Code, current.Pc, current.Base, baseFrames);
                }
                else
                {
                    // What the tail call returned is the frame's result: go on in its caller, if it has one.
                    _depth--;
                    if (_frameCount != baseFrames)
                    {
                        current = _frames[--_frameCount];
                        Run(current.Instance, current.Code, current.Pc, current.Base, baseFrames);
                    }
                }
            }

            // What nothing caught goes to the host.
            if (_raisedTag is not null)
            {
                ThrowRaised();
            }

            return TakeResults(paused.Function, top, results);
        }
        catch (WasmThrownException error) when (error.Tag.Store == this)
        {
            error.Keep(this);
            throw;
        }
        finally
        {
            EndHostEntry(in entry);
        }
    }

    // Whether the function must be interpreted under a pausable call. Asked at every call from compiled code.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool MayPause(WasmInstance instance, int function) =>
        instance.Pauses is { } known ? known[function] : FindPauses(instance, function);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool FindPauses(WasmInstance instance, int function)
    {
        if (!instance.PausesKnown)
        {
            var imports = new bool[instance.Module.Data.ImportedFunctionCount];
            for (int i = 0; i < imports.Length; i++)
            {
                WasmFunction import = instance.Functions[i];
                imports[i] = import.Instance is not null || import.Suspends;
            }

            instance.Pauses = PauseAnalysis.Of(instance.Module.Data, imports, instance.Store.PollPreparing);
            instance.PausesKnown = true;
        }

        return instance.Pauses?[function] ?? true;
    }

    // The work of taking a paused call off the store or putting it back. A frame or a kept exception is moved one
    // by one, and need not have any value slot.
    private static long MoveCost(int slots, int frames, int caught) => 1 + Work.ForSlots(slots) + frames + caught;

    // Takes the running calls off the store: the frames above baseFrames, the current one included, and the value
    // slots below the arguments of the host function, at `slot`, whose results go there later.
    private void Pause(
        WasmFunction import, WasmInstance? instance, Instruction[]? code, int pc, int fp, int slot, int baseFrames, bool tail)
    {
        object awaited = _awaited!;
        _awaited = null;
        int top = _stackTop;
        if (instance is not null)
        {
            PushFrame(instance, code!, pc, fp);
        }

        int frameCount = _frameCount - baseFrames;
        int slots = slot - top;
        int caught = 0;
        while (caught < _caughtCount && _caught[_caughtCount - 1 - caught].Call > _suspendDepth)
        {
            caught++;
        }

        // Charged before it is made. The charge is given back when the call is resumed or, if it never is, when
        // nothing reaches it any more.
        Count(MoveCost(slots, frameCount, caught));
        var charge = new Charge(_account);
        long size = PausedCallBytes + (16L * slots) + (32L * frameCount) + (32L * caught);
        charge.Grow(size, metered: false);

        // A meter is told only of what resumed calls have not already paid for: a resume may come under another
        // budget than its pause, where nothing can be given back.
        long reused = Math.Min(size, _resumedBytes);
        _account.Meter?.Invoke(size - reused);
        _resumedBytes -= reused;

        var frames = new Frame[frameCount];
        int extent = slots + FrameLayout.Width(import.FunctionType.Results.AsSpan());
        for (int i = 0; i < frameCount; i++)
        {
            Frame frame = _frames[baseFrames + i];
            frame.Base -= top;
            frames[i] = frame;
            if (ByInstructions.TryGetValue(frame.Code, out FunctionCode? function))
            {
                extent = Math.Max(extent, frame.Base + function.FrameSlots);
            }
        }

        var kept = new (int Call, int Block, WasmThrownException Exception)[caught];
        for (int i = caught - 1; i >= 0; i--)
        {
            (int call, int block, WasmThrownException exception) = _caught[--_caughtCount];
            _caught[_caughtCount] = default;
            kept[i] = (call - _suspendDepth, block, exception);
        }

        _paused = new PausedCall
        {
            Awaited = awaited,
            Import = import,
            Frames = frames,
            Stack = _stack.AsSpan(top, slots).ToArray(),
            References = _references.AsSpan(top, slots).ToArray(),
            Caught = kept,
            Slot = slots,
            Extent = extent,
            Depth = _depth - _suspendDepth,
            Tail = tail,
            Charge = charge,
            Size = size,
        };
    }

    // What a call from the host gives: its results, or itself if it paused.
    private PausedCall? TakeResults(WasmFunction function, int top, Span<WasmValue> results)
    {
        if (_paused is { } paused)
        {
            _paused = null;
            paused.Function = function;
            return paused;
        }

        int slot = top;
        for (int i = 0; i < results.Length; i++)
        {
            WasmValueType type = function.FunctionType.Results[i];
            results[i] = ReadValue(slot, type);
            slot += FrameLayout.Width(type);
        }

        return null;
    }

    // Before _depth is raised again: the entries' depths are counted from it.
    private void RestoreCaught((int Call, int Block, WasmThrownException Exception)[] caught)
    {
        foreach ((int call, int block, WasmThrownException exception) in caught)
        {
            int depth = _depth;
            _depth += call;
            Keep(block, exception);
            _depth = depth;
        }
    }

    /// <summary>A call taken off the store until what it waits for is there. It holds no part of the store.</summary>
    internal sealed class PausedCall
    {
        /// <summary>What the host function said it waits for.</summary>
        public required object Awaited { get; init; }

        /// <summary>The host function it paused in.</summary>
        public required WasmFunction Import { get; init; }

        /// <summary>The function the host called, whose results the call gives in the end.</summary>
        public WasmFunction Function { get; set; } = null!;

        // The frames, the current one last, and value slots; positions count from where the call's stack began.
        internal Frame[]? Frames;
        internal ulong[]? Stack;
        internal object?[]? References;
        internal (int Call, int Block, WasmThrownException Exception)[]? Caught;

        internal required int Slot { get; init; }

        internal required int Extent { get; init; }

        internal required int Depth { get; init; }

        internal required bool Tail { get; init; }

        internal required Charge Charge { get; init; }

        internal required long Size { get; init; }

        internal void Release()
        {
            Frames = null;
            Stack = null;
            References = null;
            Caught = null;
            Charge.TryResize(0, metered: false);
        }
    }
}

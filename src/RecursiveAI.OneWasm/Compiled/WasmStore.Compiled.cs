using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using RecursiveAI.OneWasm.Binary;
using RecursiveAI.OneWasm.Runtime;
using RecursiveAI.OneWasm.Runtime.Compiled;
using RecursiveAI.OneWasm.Runtime.Interpreter;

namespace RecursiveAI.OneWasm;

/// <content>The compiled tier: when to compile, and calls into and out of compiled code.</content>
public sealed partial class WasmStore
{
    // The most host stack compiled frames (and the interpreters they call) may take, by their estimates, before
    // further calls are interpreted, which takes none. Frames take half their estimates at most and as a rule far
    // less, so what is used is small beside any thread's stack, and code which calls the host from deep down finds
    // about as much room in either tier.
    private const int HostStackBudget = 1024 * 1024;

    // The same for calls from one direct method to the next. Estimates are several times what frames take as a
    // rule, and a smaller budget would leave ordinary recursion to the interpreter; the looks at
    // the thread's stack are what keep these calls inside it.
    private const int DirectStackBudget = 4 * HostStackBudget;

    // What an interpreter loop entered from compiled code takes.
    private const int InterpreterStackBytes = 1024;

    // Calls between interpreted functions take no host stack, but each change from compiled code to the
    // interpreter and back does. Up to this many changes, one inside another, compiled code is entered on the looks
    // made for any call. Further in, each entry needs a look of its own that finds room to spare (see TryInvoke).
    // The budget of estimates bounds how many there are: every change counts InterpreterStackBytes of it.
    private const int FreeTierChanges = 8;
    private const int NoCompiledCode = int.MaxValue / 2;
    private int _tierChanges;

    // The work between two looks for a hot loop, at most.
    private const int SliceWhenCompiling = 10_000;

    // Makes the interpreter's next loop turn call Turn.
    private volatile bool _attention;

    private int _hostStack;

    // The host stack. A look at it is TryEnsureSufficientExecutionStack, which finds 128 KB free in a 64-bit process
    // and 64 KB in a 32-bit one. Two rules keep compiled code inside it, and neither relies on knowing how large a
    // frame that is not small will be:
    // - A function whose simple figure is above CompiledBody.SmallFrame looks on every call, from inside its frame.
    //   Its frame is there before the look: it is small beside a look (see IlCompiler), so it fits in what the look before left, with room for the interpreter to take over,
    //   for a trap or a limit to be thrown, and for a host function. One without a direct method is looked at just
    //   before its frame is made instead, in TryInvoke.
    // - Small frames are never larger than their estimates, and may go without a look while the estimates stay
    //   below _hostLimit. It is set by a look that finds further room free (HasRoomToSpare), so that the fallback
    //   still finds what it asks for, and lowered by every function that is not small.

    // The estimate direct methods may reach before the next such look.
    private int _hostLimit;

    // How much of the estimate they use between those looks, and how far above the current frame the limit may
    // stay. A look finds 192 KB, 80 KB in a 32-bit process, where both are half: room for the window, a frame not
    // yet looked at and what that calls. A small function that goes without a look so has at least 112 KB free
    // (40 KB): 192 less the window, or, after a call from the host, 128 less a step.
    // After a function that is not small, the limit is at most two steps above it.
    private static readonly int HostStackStep = Environment.Is64BitProcess ? 16 * 1024 : 8 * 1024;
    private static readonly int HostStackWindow = Environment.Is64BitProcess ? 80 * 1024 : 40 * 1024;

    // The most entries at loop headers that one function gets.
    internal const int MaxLoopEntries = 4;

    // Compiled code may take this fraction of the store's memory limit, on top of it.
    private const int CodeShare = 8;

    private readonly CompileRequests _requests = new();

    private Account? _codeAccount;

    internal CompileRequests Requests => _requests;

    /// <summary>What compiled code is charged to.</summary>
    internal long CompiledBytes => _codeAccount?.Bytes ?? 0;

    /// <summary>How code is run; default <see cref="WasmExecutionMode.Auto"/>. It applies to calls made after it is set.</summary>
    public WasmExecutionMode ExecutionMode { get; set; } = DefaultExecutionMode;

    // What tests set to run every test through compiled code.
    internal static WasmExecutionMode DefaultExecutionMode { get; set; }

    // Tests set this so that a fault in the compiler is seen; otherwise the function just stays interpreted.
    internal static bool ThrowOnCompileFailure { get; set; }

    // Calls of a function before it is compiled under Auto.
    internal int CallThreshold { get; set; } = DefaultCallThreshold;

    // Compile a loop at its first turn, not when it has proved hot; for tests.
    internal bool CompileLoopsAtOnce { get; set; } = DefaultCompileLoopsAtOnce;

    internal bool CompileInBackground { get; set; } = DefaultCompileInBackground;

    internal static int DefaultCallThreshold { get; set; } = 500;

    internal static bool DefaultCompileLoopsAtOnce { get; set; }

    internal static bool DefaultCompileInBackground { get; set; } = true;

    private bool CompilesInBackground => CompileInBackground && ExecutionMode != WasmExecutionMode.Eager;

    // Only this store's thread adds to the count, so there is still room when it asks.
    private bool QueueIsFull => Volatile.Read(ref _requests.Waiting) >= CompileRequests.MaxWaiting;

    // Asked at every call the interpreter makes. Its loop is a method so large that the .NET compiler stops inlining
    // on its own before it gets there, and would leave this a call.
    private bool Compiling
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => RuntimeFeature.IsDynamicCodeSupported && RuntimeFeature.IsDynamicCodeCompiled
            && ExecutionMode != WasmExecutionMode.InterpreterOnly;
    }

    // A call whose arguments are at fp, from compiled code.
    private void Dispatch(WasmFunction callee, WasmInstance caller, int fp)
    {
        if (callee.Instance is not { } instance)
        {
            CallHost(callee, fp, caller);
            return;
        }

        FunctionCode code = Enter(callee, instance, fp);
        if (!TryRunCompiled(callee, instance, code, fp))
        {
            Interpret(instance, code, fp, stay: false);
        }
    }

    // Runs a function just entered in the interpreter, on behalf of compiled code. With stay, nothing it calls is
    // compiled code: _hostStack at NoCompiledCode refuses it all.
    private void Interpret(WasmInstance instance, FunctionCode code, int fp, bool stay)
    {
        int stack = _hostStack;
        EnsureHostStack();
        _hostStack = stay ? NoCompiledCode : stack + InterpreterStackBytes;
        _tierChanges++;
        try
        {
            Run(instance, code, fp);
        }
        finally
        {
            _tierChanges--;
            _hostStack = stack;
        }
    }

    // Runs the function just entered at fp, if it has compiled code and the host stack allows.
    private bool TryRunCompiled(WasmFunction function, WasmInstance instance, FunctionCode code, int fp)
    {
        if (!Compiling || instance.Module.Data.SharesMemory || (_suspendable && MayPause(instance, code.FunctionIndex)))
        {
            return false;
        }

        CompiledBody? body = function.Compiled ?? TierUp(function, instance, code);
        if (body is null || !TryInvoke(body, instance, fp))
        {
            return false;
        }

        _depth--;
        return true;
    }

    // Runs compiled code on behalf of the interpreter or the host, if TryRunCompiled would. What it raised and
    // did not catch is left for the caller to see. A module without tags lets it pass as a .NET exception, with
    // frames still counted.
    private bool TryCallCompiled(WasmFunction function, WasmInstance instance, FunctionCode code, int fp)
    {
        int depth = _depth;
        int stack = _hostStack;
        try
        {
            return TryRunCompiled(function, instance, code, fp);
        }
        catch (WasmThrownException error) when (error.Tag.Store == this)
        {
            DropTrace(error);
            SetRaised(error, LeaveCompiled(depth, stack) + TakePassed(error));
            return true;
        }
    }

    // An exception that has left compiled frames has a trace with an entry for each of them, far more than it is
    // charged for, and a handler may keep it. Thrown afresh, it has a trace of this one frame.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void DropTrace(WasmThrownException error)
    {
        try
        {
            throw error;
        }
        catch (WasmThrownException)
        {
        }
    }

    // Forgets the compiled frames an exception has left; depth counts the outermost of them.
    private int LeaveCompiled(int depth, int hostStack)
    {
        int frames = _depth - (depth - 1);
        _depth = depth - 1;
        _hostStack = hostStack;
        Settle(hostStack);
        return frames;
    }

    private bool TryInvoke(CompiledBody body, WasmInstance instance, int fp)
    {
        int stack = _hostStack;
        if (stack + body.StackBytes > HostStackBudget || !RuntimeHelpers.TryEnsureSufficientExecutionStack())
        {
            return false;
        }

        // A method without a direct one, which may call itself through the store, asks for the room a direct call
        // does, at the same steps: what it hands over to at the bottom needs it. One with a direct method does that
        // itself.
        //
        // Past FreeTierChanges every entry looks, whatever _hostLimit holds, so nothing rests on what the frames of
        // the changes above took. The look finds 192 KB free (80 KB in a 32-bit process). Until the next one, there
        // are only small frames within a step of estimate (16 KB) above here, and at most one larger frame that looks
        // from inside itself; a change back to the interpreter and a call of the host look for their own 128 KB.
        if ((_tierChanges >= FreeTierChanges || (body.Direct is null && stack + body.StackBytes > _hostLimit))
            && !MoreHostStack(stack + body.StackBytes))
        {
            return false;
        }

        // What is below may include interpreter frames, so direct calls look again from here. A method with a
        // direct one counts its own stack there.
        _hostLimit = Math.Min(_hostLimit, stack + HostStackStep);
        if (body.Direct is null)
        {
            _hostStack = stack + body.StackBytes;
        }

        body.Method(this, instance, fp);
        _hostStack = stack;
        Settle(stack);
        return true;
    }

    // The function's compiled code, once it is hot enough and there is code to use.
    private CompiledBody? TierUp(WasmFunction function, WasmInstance instance, FunctionCode code)
    {
        Tiering tiering = code.Tiering;
        CompiledUnit unit = tiering.Entry;
        if (function.NotCompilable
            || (!unit.Requested && ExecutionMode != WasmExecutionMode.Eager && ++tiering.Calls < CallThreshold))
        {
            return null;
        }

        CompiledBody? body = Obtain(instance, code, unit, -1);
        function.Compiled = body;
        if (body is not null)
        {
            instance.Direct[function.Index - instance.Module.Data.ImportedFunctionCount] = body.Direct;
        }

        function.NotCompilable = unit.Failed;
        return body;
    }

    // The code of one way into a function, if it is there and the instance has paid for it; else asks for it.
    // The instance pays before the code is made, the most it can come to, and gets the difference back once it
    // is there. Compiled code has its own share of the store's limit, so that it never takes memory the module
    // could use when interpreted; when the share is used up, the function stays interpreted.
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "What is asked of the compiler here is arithmetic.")]
    private CompiledBody? Obtain(WasmInstance instance, FunctionCode code, CompiledUnit unit, int loop)
    {
        Dictionary<CompiledUnit, long> paid = instance.CompiledCharges;
        Charge charge = instance.CompiledCharge ??= new Charge(_codeAccount ??= new Account(Limits.MaxStoreBytes / CodeShare, collects: false));
        if (unit.Failed)
        {
            if (paid.Remove(unit, out long refund))
            {
                charge.TryGrow(-refund);
            }

            return null;
        }

        ModuleData module = instance.Module.Data;
        CompiledBody? body = unit.Body;

        // Nothing is paid for code that cannot be asked for now, or is already on its way: what it could come to is
        // many times what it takes, and held for everything a large program is waiting for, it would use up the
        // allowance. A store that finds another's request pays when the code is there. This also keeps the calls
        // made while waiting cheap.
        if (body is null && (unit.Requested || (CompilesInBackground && QueueIsFull)))
        {
            return null;
        }

        if (!paid.TryGetValue(unit, out long charged))
        {
            charged = body?.Bytes
                ?? CompiledBody.Cost(IlCompiler.MostIl(code, module.Bodies[code.FunctionIndex - module.ImportedFunctionCount].Length));
            if (!charge.TryGrow(charged))
            {
                return null;
            }

            paid.Add(unit, charged);
        }

        if (body is null)
        {
            if (!unit.Requested)
            {
                Request(module, code, unit, loop);
                body = unit.Body;
            }

            if (body is null)
            {
                // Compiled here and refused: nothing may ask again, so the charge goes back now.
                if (unit.Failed && paid.Remove(unit))
                {
                    charge.TryGrow(-charged);
                }

                return null;
            }
        }

        // The way in from a frame can take the code a little past what was paid ahead.
        if (body.Bytes != charged)
        {
            if (!charge.TryGrow(body.Bytes - charged))
            {
                return null;
            }

            paid[unit] = body.Bytes;
        }

        return body;
    }

    // A loop turn of the interpreter that needs more than counting. True when compiled code has taken the frame
    // over at the loop's header, the instruction at start, and run the function to its return, or to something
    // raised and not caught, as by TryCallCompiled.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool Turn(WasmInstance instance, Instruction[] instructions, int start, int fp)
    {
        if (_fuel < 0 || _terminated)
        {
            Refill();
        }

        bool compiling = Compiling;
        _attention = compiling && CompileLoopsAtOnce;

        // Terminate or the alarm may have set the flag just before it was cleared.
        Interlocked.MemoryBarrier();
        if (_terminated)
        {
            Refill();
        }

        if (!compiling || instance.Module.Data.SharesMemory || !ByInstructions.TryGetValue(instructions, out FunctionCode? code)
            || (_suspendable && MayPause(instance, code.FunctionIndex)))
        {
            return false;
        }

        int depth = _depth;
        int stack = _hostStack;
        try
        {
            return TryEnterLoop(instance, code, start, fp);
        }
        catch (WasmThrownException error) when (error.Tag.Store == this)
        {
            // The frame stays counted, as after a return.
            DropTrace(error);
            SetRaised(error, LeaveCompiled(depth, stack) + TakePassed(error));
            _depth = depth;
            return true;
        }
    }

    private bool TryEnterLoop(WasmInstance instance, FunctionCode code, int start, int fp)
    {
        int loop = Array.IndexOf(code.LoopStarts, start);
        if (loop < 0)
        {
            return false;
        }

        Tiering tiering = code.Tiering;
        CompiledUnit?[] loops = tiering.Loops ?? Interlocked.CompareExchange(
            ref tiering.Loops, new CompiledUnit?[code.LoopStarts.Length], null) ?? tiering.Loops;
        CompiledUnit unit = Volatile.Read(ref loops[loop])
            ?? Interlocked.CompareExchange(ref loops[loop], new CompiledUnit(), null) ?? loops[loop]!;
        if (!unit.Requested)
        {
            // Each loop entry is the whole function compiled once more, so there are few, and each one after the
            // first needs a loop that has been seen much hotter: 2 looks, then 8, 32 and 128. One may be chance.
            int entries = tiering.LoopEntries;
            if (entries >= MaxLoopEntries || (!CompileLoopsAtOnce && ++unit.Looks < 2 << (2 * entries)))
            {
                return false;
            }
        }

        CompiledBody? body = Obtain(instance, code, unit, loop);
        return body is not null && TryInvoke(body, instance, fp);
    }

    // Compiles the function, from its start (loop -1) or from a loop header. A store has only so many requests
    // waiting; one that is turned away is made again when the function or the loop is next looked at.
    private void Request(ModuleData module, FunctionCode code, CompiledUnit unit, int loop)
    {
        // Checked again here for the analysis of trimmed and native builds.
        if (!RuntimeFeature.IsDynamicCodeSupported)
        {
            return;
        }

        bool background = CompilesInBackground;
        CompileRequests requests = _requests;
        // Compiling on this thread takes stack of its own, and code may be asked for deep in a recursion.
        if (!background && !RuntimeHelpers.TryEnsureSufficientExecutionStack())
        {
            return;
        }

        unit.Requested = true;
        if (loop >= 0)
        {
            Interlocked.Increment(ref code.Tiering.LoopEntries);
        }

        if (!background)
        {
            Compile(module, code, unit, loop);
            return;
        }

        // The queued work holds no store, so that one that is dropped can be collected.
        Interlocked.Increment(ref requests.Waiting);
        CompileQueue.Add(() =>
        {
            if (requests.Stopped)
            {
                // Another store of the module may still want it.
                if (loop >= 0)
                {
                    Interlocked.Decrement(ref code.Tiering.LoopEntries);
                }

                unit.Requested = false;
            }
            else if (RuntimeFeature.IsDynamicCodeSupported)
            {
                Compile(module, code, unit, loop);
            }

            Interlocked.Decrement(ref requests.Waiting);
        });
    }

    [RequiresDynamicCode("Emits IL.")]
    private static void Compile(ModuleData module, FunctionCode code, CompiledUnit unit, int loop)
    {
        try
        {
            CompiledBody? body = IlCompiler.Compile(module, code.FunctionIndex, code, loop);
            unit.Body = body;
            unit.Failed = body is null;
        }
        // Whatever goes wrong, the function still runs: interpreted. On a background thread an exception would
        // also end the process.
        catch (Exception) when (!ThrowOnCompileFailure)
        {
            unit.Failed = true;
        }
    }

    // What follows is called by compiled code.

    // What Enter does, but for clearing locals, which a direct method has as its own. False when the function is
    // to be interpreted, for want of host stack; nothing has been counted then.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool EnterDirect(int frameEnd, long units, int stackBytes)
    {
        int stack = _hostStack + stackBytes;
        if (stack > _hostLimit && !MoreHostStack(stack))
        {
            return false;
        }

        // The figure is a constant of the method that calls this, so a small one pays nothing for this.
        if (stackBytes > CompiledBody.SmallFrame)
        {
            if (!RuntimeHelpers.TryEnsureSufficientExecutionStack())
            {
                return false;
            }

            _hostLimit = Math.Min(_hostLimit, stack + (2 * HostStackStep));
        }

        Count(units);
        if (_depth >= _maxCallDepth)
        {
            Traps.Limit(WasmLimitKind.CallDepth, "The call stack is exhausted.");
        }

        Reserve(frameEnd);
        _depth++;
        _hostStack = stack;
        return true;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool MoreHostStack(int stack)
    {
        if (stack > DirectStackBudget || !RuntimeHelpers.TryEnsureSufficientExecutionStack() || !HasRoomToSpare())
        {
            return false;
        }

        _hostLimit = Math.Min(DirectStackBudget, stack + HostStackStep);
        return true;
    }

    // Whether there is room for more than the interpreter and the host need: direct calls stop while there
    // still is, so that what they hand over to can run as it would without them. It asks
    // TryEnsureSufficientExecutionStack from below a frame of its own of at least 64 KB (16 KB in a 32-bit
    // process), so with the look the caller has made, which also covers that frame, 192 KB are free (80 KB).
    //
    // Clearing such a frame costs about a microsecond, too much for each climb. The .NET compiler clears declared
    // locals, but not the temporary it makes for a struct that a call returns, so LookBelowSpare has one for a call
    // that is never made. .NET promises no such temporary: each process first counts how many of these frames fit
    // on a thread of known size, and where more fit than frames that large would, clears the room as before.
    private static bool HasRoomToSpare()
    {
        int known = s_spareFrame;
        if (known == 0)
        {
            // Threads that come here together each find the same answer.
            s_spareFrame = known = SpareFrameIsThere() ? 1 : -1;
        }

        return known > 0 ? LookBelowSpare(0) != 0 : ClearSpare();
    }

    // A quarter more than is needed, so that the count below can tell a frame of the needed size from a smaller
    // one without knowing what a new thread has already used.
    private const int SpareBytes64 = 80 * 1024;
    private const int SpareBytes32 = 20 * 1024;

    // 0 until known, 1 when LookBelowSpare has its frame, -1 when it does not.
    private static volatile int s_spareFrame;

    // Never set: the .NET compiler cannot know that, and so keeps the call and the temporary for its result.
    private static volatile bool s_spareWanted;

    // The looks that succeed, one below another's frame, up to one more than further.
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static int LookBelowSpare(int further)
    {
        if (s_spareWanted && (Environment.Is64BitProcess ? Spare64().First : Spare32().First) != 0)
        {
            return 0;
        }

        if (!RuntimeHelpers.TryEnsureSufficientExecutionStack())
        {
            return 0;
        }

        return further == 0 ? 1 : 1 + LookBelowSpare(further - 1);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Room64 Spare64() => default;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Room32 Spare32() => default;

    // Nests looks on a thread of known size, until one fails for want of stack: with n that succeeded, n + 1 frames
    // and a look did not fit, so each takes more than 1 MB (256 KB) less what the thread had used, over n + 1. For
    // n at most 14 that is at least the 64 KB (16 KB) needed, the use being under 64 KB (16 KB). Frames of the size
    // asked for give 12. A count far below that means the thread did not get its size, and more than 14 that the
    // frames are smaller or the thread larger: both end in clearing.
    internal static bool SpareFrameIsThere()
    {
        int room = Environment.Is64BitProcess ? 1024 * 1024 : 256 * 1024;
        int look = Environment.Is64BitProcess ? 128 * 1024 : 64 * 1024;
        int fitted = 0;
        try
        {
            var thread = new Thread(() => fitted = LookBelowSpare(64), look + room);
            thread.Start();
            thread.Join();
        }
        catch (Exception error) when (error is OutOfMemoryException or ThreadStartException or PlatformNotSupportedException)
        {
            return false;
        }

        return fitted is >= 10 and <= 14;
    }

    [StructLayout(LayoutKind.Sequential, Size = SpareBytes64)]
    private struct Room64
    {
        public byte First;
    }

    [StructLayout(LayoutKind.Sequential, Size = SpareBytes32)]
    private struct Room32
    {
        public byte First;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool ClearSpare()
    {
        // Half of what the look before it found; in a 32-bit process, a quarter.
        Span<byte> spare = stackalloc byte[Environment.Is64BitProcess ? 64 * 1024 : 16 * 1024];
        spare[^1] = 1;
        return spare[^1] == 1 && RuntimeHelpers.TryEnsureSufficientExecutionStack();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void LeaveDirect(int stackBytes)
    {
        _depth--;
        Settle(_hostStack -= stackBytes);
    }

    // What a look found holds near where it was made. Frames take no more than their estimates, so from a frame
    // below, a climb of HostStackWindow adds no more than that to what was in use at the look; far further below,
    // the limit comes down, and the next climb looks again. The window is wider than the frames of all but the
    // largest functions, so that calling a large function over and over does not look each time.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Settle(int stack)
    {
        if (_hostLimit - stack > HostStackWindow)
        {
            _hostLimit = stack + HostStackStep;
        }
    }

    private void InterpretDirect(WasmInstance instance, int function, int fp)
    {
        WasmFunction callee = instance.Functions[function];

        // The thread is running low, or the budget is spent: going back to compiled code further in would take
        // more of the stack, turn after turn.
        Interpret(instance, Enter(callee, instance, fp), fp, stay: true);
        if (_raisedTag is not null && instance.Module.Data.Tags.Length == 0)
        {
            PassRaised();
        }
    }

    // Counts a loop turn for compiled code; true when the slice is over, or something waits to be looked at.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TurnDue() => --_fuel < 0 || _terminated;

    // Takes back what Enter counted and added to the depth, for a direct method to do again.
    private void UndoEnter(long units)
    {
        _fuel += units;
        _depth--;
    }

    private void RedoEnter() => _depth++;

    // The direct method for a call through a table, if the callee is this instance's and has one. Traps as the
    // call would.
    private static Delegate? FindDirect(WasmInstance instance, int table, int element, int type)
    {
        WasmFunction callee = IndirectCallee(instance, table, (uint)element, type);
        return callee.Instance == instance ? instance.Direct[callee.Index - instance.Module.Data.ImportedFunctionCount] : null;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ChargeStretch() => Count();

    private void CallDirect(WasmInstance instance, int function, int fp) => CallSlow(instance.Functions[function], instance, fp);

    private void CallTable(WasmInstance instance, int table, int element, int type, int fp) =>
        CallSlow(IndirectCallee(instance, table, (uint)element, type), instance, fp);

    private void BulkCompiled(WasmInstance instance, Op op, int a, int b, int c, int fp)
    {
        var instruction = new Instruction { Op = op, A = a, B = b, C = c };
        Bulk(instance, in instruction, fp);
    }
}

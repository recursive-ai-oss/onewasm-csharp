using System.Diagnostics;
using System.Runtime.CompilerServices;
using RecursiveAI.OneWasm.Binary;
using RecursiveAI.OneWasm.Runtime;
using RecursiveAI.OneWasm.Runtime.Interpreter;
using RecursiveAI.OneWasm.Types;

namespace RecursiveAI.OneWasm;

/// <content>Calls, the stack and the work budget.</content>
public sealed partial class WasmStore
{
    // Translations hold indexes, not objects, so every store can share those of a module.
    private static readonly ConditionalWeakTable<ModuleData, FunctionCode?[]> Translations = [];

    // The interpreter's frames hold instructions; this gives the function they are of.
    private static readonly ConditionalWeakTable<Instruction[], FunctionCode> ByInstructions = [];

    private readonly Account _account;

    // Address space reserved for the growth of shared memories made here; no bytes are charged for it.
    private readonly Account _reservations;
    private readonly int _maxCallDepth;
    private readonly Charge _stackCharge;

    // A type's entry stays for the store's life, since instances hold it, so each new one is charged.
    private readonly Charge _typeCharge;
    private readonly Dictionary<TypeDefinition, RuntimeType> _types = [];
    private readonly ObjectHeap _heap;

    private ulong[] _stack = [];
    private object?[] _references = [];

    // Where a call from the host puts its frame.
    private int _stackTop;

    // The end of the highest frame since the outermost call began.
    private int _highWater;

    private Frame[] _frames = [];
    private int _frameCount;
    private int _highFrames;
    private int _depth;
    private int _entries;

    private WasmValue[] _hostValues = [];
    private int _hostValueCount;

    // Work: _fuel is what is left of the slice granted from _reserve. The slice ends where something is due.
    private long _fuel;
    private long _slice;
    private long _reserve;
    private long _sinceCheckpoint;
    private long _deadline;
    private Timer? _alarm;
    private volatile bool _terminated;

    // Set when running code must stop: the store was terminated, or the time is up.
    private volatile bool _interrupt;

    internal void CheckValue(in WasmValue value, WasmValueType type, string parameter)
    {
        if (Refusal(value, type) is { } reason)
        {
            throw new ArgumentException(reason, parameter);
        }
    }

    // Why the host's value may not be used as one of the type, or null. A reference is judged by what it refers
    // to, within its own hierarchy.
    private string? Refusal(in WasmValue value, WasmValueType type)
    {
        if (!type.IsReference || !value.Type.IsReference || value.Type.Top != type.Top)
        {
            return value.Type == type && !type.IsReference ? null : $"The value is {value.Type}, not {type}.";
        }

        WasmStore? owner = value.Reference switch
        {
            WasmFunction function when type.Top == 0x70 => function.Store,
            WasmObject made => made.Type.Store,
            WasmThrownException exception when type.Top == 0x69 => exception.Tag.Store,
            _ => null,
        };
        return owner is not null && owner != this ? "The reference belongs to another store."
            : Casts.Is(value.Reference, type) ? null
            : $"The value is not of the type {type}.";
    }

    /// <summary>
    /// A call from the host. A pausable one may give back the paused call instead of filling
    /// <paramref name="results"/>; see <see cref="Resume"/>. Other calls always give null.
    /// </summary>
    internal PausedCall? Invoke(
        WasmFunction function, ReadOnlySpan<WasmValue> arguments, Span<WasmValue> results, bool suspendable = false)
    {
        WasmFunctionType type = function.FunctionType;
        if (arguments.Length != type.Parameters.Length)
        {
            throw new ArgumentException($"The function takes {type.Parameters.Length} arguments.", nameof(arguments));
        }

        if (results.Length != type.Results.Length)
        {
            throw new ArgumentException($"The function returns {type.Results.Length} results.", nameof(results));
        }

        for (int i = 0; i < arguments.Length; i++)
        {
            CheckValue(arguments[i], type.Parameters[i], nameof(arguments));
        }

        ThrowIfTerminated();
        EnsureHostStack();

        HostEntry entry = BeginHostEntry(suspendable);
        try
        {
            int top = entry.Top;
            int end = top + Math.Max(
                FrameLayout.Width(type.Parameters.AsSpan()), FrameLayout.Width(type.Results.AsSpan()));
            Reserve(end);
            int slot = top;
            foreach (WasmValue argument in arguments)
            {
                WriteValue(slot, argument);
                slot += FrameLayout.Width(argument.Type);
            }

            if (function.Instance is { } instance)
            {
                FunctionCode code = Enter(function, instance, top);
                if (!TryCallCompiled(function, instance, code, top, out WasmThrownException? thrown, out int crossed))
                {
                    Run(instance, code, top);
                }
                else if (thrown is not null)
                {
                    Count(crossed);
                    throw thrown;
                }
            }
            else
            {
                CallHost(function, top, null);
                if (_awaited is not null)
                {
                    Pause(function, null, null, 0, 0, top, _frameCount, tail: false);
                }
            }

            return TakeResults(function, top, results);
        }
        catch (WasmThrownException thrown) when (thrown.Tag.Store == this)
        {
            thrown.Keep(this);
            throw;
        }
        finally
        {
            EndHostEntry(in entry);
        }
    }

    // What a call from the host changes and puts back, whether it returns, throws or pauses.
    private HostEntry BeginHostEntry(bool suspendable)
    {
        var entry = new HostEntry(_depth, _frameCount, _stackTop, _hostStack, _suspendable, _suspendDepth);
        if (_entries++ == 0)
        {
            StartClock();
        }

        _suspendable = suspendable;
        _suspendDepth = _depth;
        return entry;
    }

    private void EndHostEntry(in HostEntry entry)
    {
        try
        {
            ReportWork();
        }
        finally
        {
            Leave(in entry);
        }
    }

    private void Leave(in HostEntry entry)
    {
        (_depth, _frameCount, _stackTop, _hostStack, _suspendable, _suspendDepth) = entry;
        if (--_entries == 0)
        {
            // Nothing left over may keep objects alive.
            Array.Clear(_references, 0, _highWater);
            Array.Clear(_frames, 0, _highFrames);
            Array.Clear(_caught, 0, _caughtCount);
            _caughtCount = 0;
            _highWater = 0;
            _highFrames = 0;
        }
    }

    private readonly record struct HostEntry(
        int Depth, int Frames, int Top, int HostStack, bool Suspendable, int SuspendDepth);

    private WasmValue ReadValue(int slot, WasmValueType type) => WasmValue.FromRaw(
        type, _stack[slot], type == WasmValueType.V128 ? _stack[slot + 1] : 0, type.IsReference ? _references[slot] : null);

    private void WriteValue(int slot, in WasmValue value)
    {
        if (value.Type.IsReference)
        {
            _references[slot] = value.Reference;
            return;
        }

        _stack[slot] = value.RawLow;
        if (value.Type == WasmValueType.V128)
        {
            _stack[slot + 1] = value.RawHigh;
        }
    }

    // Sets the deadline of what the host is starting, if execution time is limited.
    private void StartClock()
    {
        if (Limits.MaxExecutionTime is { } time)
        {
            double ticks = time.TotalSeconds * Stopwatch.Frequency;
            long now = Stopwatch.GetTimestamp();
            _deadline = ticks < long.MaxValue - now ? now + (long)ticks : long.MaxValue;

            // The clock is read when a slice ends, so this work must not inherit a longer one.
            EndSlice();
            Continue();

            // A loop turn can take any time, so slices alone would see the deadline late.
            _alarm ??= new Timer(
                static state =>
                {
                    if (((WeakReference<WasmStore>)state!).TryGetTarget(out WasmStore? store))
                    {
                        store.Alarm();
                    }
                },
                new WeakReference<WasmStore>(this),
                Timeout.Infinite,
                Timeout.Infinite);
            SetAlarm(deadline: _deadline, now);
        }
    }

    private void SetAlarm(long deadline, long now)
    {
        // Rounded up, and no further ahead than a timer can be set; it looks again when it fires.
        double milliseconds = Math.Ceiling((deadline - now) * 1000.0 / Stopwatch.Frequency);
        _alarm!.Change((long)Math.Clamp(milliseconds, 1, int.MaxValue), Timeout.Infinite);
    }

    // On a thread of the pool.
    private void Alarm()
    {
        long deadline = Volatile.Read(ref _deadline);
        long now = Stopwatch.GetTimestamp();
        if (now < deadline)
        {
            SetAlarm(deadline, now);
            return;
        }

        _interrupt = true;
        _attention = true;
    }

    // Takes back a request to stop that was for an earlier deadline.
    private void Continue()
    {
        _interrupt = false;

        // Terminate may have set the flag just before it was cleared.
        Interlocked.MemoryBarrier();
        if (_terminated)
        {
            _interrupt = true;
        }
    }

    private static void EnsureHostStack()
    {
        if (!RuntimeHelpers.TryEnsureSufficientExecutionStack())
        {
            Traps.Limit(WasmLimitKind.CallDepth, "The call stack is exhausted.");
        }
    }

    private void ThrowIfTerminated()
    {
        if (_terminated)
        {
            Traps.Limit(WasmLimitKind.Terminated, "The store was terminated.");
        }
    }

    // Makes sure of the slots below end.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Reserve(long end)
    {
        if (end > _stack.Length)
        {
            GrowStack(end);
        }

        if (end > _highWater)
        {
            _highWater = (int)end;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void GrowStack(long end)
    {
        if (end > Math.Min(Limits.MaxStackSlots, Array.MaxLength))
        {
            Traps.Limit(WasmLimitKind.CallDepth, "The call stack is exhausted.");
        }

        int size = (int)Math.Min(
            Math.Max(end, Math.Max(256, _stack.Length * 2L)), Math.Min(Limits.MaxStackSlots, Array.MaxLength));
        if (!_stackCharge.TryResize(size * 16L))
        {
            Traps.Limit(WasmLimitKind.Memory, "The store's memory limit is reached.");
        }

        try
        {
            var stack = new ulong[size];
            var references = new object?[size];
            _stack.CopyTo(stack, 0);
            _references.CopyTo(references, 0);
            _stack = stack;
            _references = references;
        }
        catch (OutOfMemoryException)
        {
            throw new WasmLimitException(WasmLimitKind.Memory, "The value stack could not be allocated.");
        }
    }

    // Makes the frame of a WebAssembly function whose arguments are at fp. Inlined, like the other steps of a
    // call, because calls are most of what some code does.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private FunctionCode Enter(WasmFunction function, WasmInstance instance, int fp)
    {
        FunctionCode code = function.Code ?? Prepare(function, instance);
        int locals = code.LocalsEnd - code.ParameterSlots;
        Count(1 + Work.ForSlots(locals));
        if (_depth >= _maxCallDepth)
        {
            Traps.Limit(WasmLimitKind.CallDepth, "The call stack is exhausted.");
        }

        Reserve((long)fp + code.FrameSlots);
        if (locals != 0)
        {
            _stack.AsSpan(fp + code.ParameterSlots, locals).Clear();
            if (code.HasReferenceLocals)
            {
                _references.AsSpan(fp + code.ParameterSlots, locals).Clear();
            }
        }

        _depth++;
        return code;
    }

    private static FunctionCode Prepare(WasmFunction function, WasmInstance instance)
    {
        ModuleData data = instance.Module.Data;
        FunctionCode?[] shared = Translations.GetValue(data, static d => new FunctionCode?[d.Bodies.Length]);
        int index = function.Index - data.ImportedFunctionCount;
        // Charged before it is made, at about its usual size, and settled below: also when another instance has
        // made it, so that the calls of a meter do not depend on that.
        long estimate = 64 + (8L * data.Bodies[index].Length);
        instance.CodeCharge.Grow(estimate);
        long settled = 0;
        FunctionCode? code;
        try
        {
            code = Volatile.Read(ref shared[index]);
            if (code is null)
            {
                code = Translator.Translate(data, function.Index);
                ByInstructions.AddOrUpdate(code.Instructions, code);
                Volatile.Write(ref shared[index], code);
            }

            settled = code.Bytes;
        }
        catch (OutOfMemoryException)
        {
            throw new WasmLimitException(WasmLimitKind.Memory, "A function could not be translated.");
        }
        finally
        {
            instance.CodeCharge.Grow(settled - estimate);
        }

        function.Code = code;
        return code;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void PushFrame(WasmInstance instance, Instruction[] code, int pc, int fp)
    {
        if (_frameCount == _frames.Length)
        {
            // Enter refuses the call that would pass the depth limit, so this stays near it.
            Array.Resize(ref _frames, Math.Max(16, _frames.Length * 2));
        }

        // A reference is stored only where it changes, which in recursion is seldom: storing one costs more than
        // comparing it.
        ref Frame frame = ref _frames[_frameCount++];
        if (frame.Instance != instance)
        {
            frame.Instance = instance;
        }

        if (frame.Code != code)
        {
            frame.Code = code;
        }

        frame.Pc = pc;
        frame.Base = fp;
        if (_frameCount > _highFrames)
        {
            _highFrames = _frameCount;
        }
    }

    // Calls a host function whose arguments are at fp, where its results go.
    private void CallHost(WasmFunction function, int fp, WasmInstance? caller)
    {
        EnsureHostStack();
        Count();
        WasmFunctionType type = function.FunctionType;
        int parameterCount = type.Parameters.Length;
        int resultCount = type.Results.Length;
        int start = _hostValueCount;
        int end = start + parameterCount + resultCount;
        if (end > _hostValues.Length)
        {
            // Callers further out keep their spans of the old array.
            _hostValues = new WasmValue[Math.Max(end, Math.Max(16, _hostValues.Length * 2))];
        }

        WasmValue[] values = _hostValues;
        Span<WasmValue> arguments = values.AsSpan(start, parameterCount);
        Span<WasmValue> results = values.AsSpan(start + parameterCount, resultCount);
        int slot = fp;
        for (int i = 0; i < parameterCount; i++)
        {
            arguments[i] = ReadValue(slot, type.Parameters[i]);
            slot += FrameLayout.Width(type.Parameters[i]);
        }

        for (int i = 0; i < resultCount; i++)
        {
            results[i] = WasmValue.Default(type.Results[i]);
        }

        int top = _stackTop;
        _stackTop = fp;
        _hostValueCount = end;
        try
        {
            ReportWork();
            function.Host!(new WasmCaller(this, caller), arguments, results);
            if (_awaited is not null)
            {
                return;
            }

            slot = fp;
            for (int i = 0; i < resultCount; i++)
            {
                WasmValue result = results[i];
                if (Refusal(result, type.Results[i]) is { } reason)
                {
                    throw new InvalidOperationException($"A host function returned a wrong result. {reason}");
                }

                WriteValue(slot, result);
                slot += FrameLayout.Width(result.Type);
            }
        }
        finally
        {
            _stackTop = top;
            _hostValueCount = start;
            values.AsSpan(start, end - start).Clear();
        }
    }

    private int GrowMemory(WasmInstance instance, uint delta) => Grow(instance.Memory!, delta);

    // The work of growing a memory, counted before it is done: the new array is zeroed and the old bytes copied.
    // A shared memory stays where it is, and only what is added is zeroed.
    private void CountGrowth(WasmMemory memory, ulong delta)
    {
        long pages = memory.PageCount;
        if (delta != 0 && delta <= (ulong)(WasmMemory.MaxPages - pages))
        {
            Count(Work.ForBytes((memory.Shared is null ? pages + (long)delta : (long)delta) * WasmMemory.PageSize));
        }
    }

    // For a growth the host is about to make for a program. A meter is told at once.
    internal void ChargeHostGrowth(WasmMemory memory, ulong delta)
    {
        CountGrowth(memory, delta);
        ReportWork();
    }

    private int Grow(WasmMemory memory, uint delta)
    {
        CountGrowth(memory, delta);

        // The Grown event runs the host's code, whose calls must go above every live frame. What they used is
        // released afterwards, or each growth would start higher than the one before.
        int top = _stackTop;
        int high = _highWater;
        _stackTop = high;
        try
        {
            return (int)memory.Grow(delta);
        }
        finally
        {
            _stackTop = top;
            if (_highWater > high)
            {
                Array.Clear(_references, high, _highWater - high);
                _highWater = high;
            }
        }
    }

    // Puts what is left of the slice back, so that the next unit of work asks for a new one.
    private void EndSlice()
    {
        _reserve += _fuel;
        _sinceCheckpoint += _slice - _fuel;
        _fuel = 0;
        _slice = 0;
    }

    // Work done or about to be done: a unit for a call or loop turn, and by size otherwise (see Work).
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Count(long units = 1)
    {
        if ((_fuel -= units) < 0 || _interrupt)
        {
            Refill();
        }
    }

    private void Refill()
    {
        ThrowIfTerminated();
        bool timed = Limits.MaxExecutionTime is not null;
        if (_fuel >= 0)
        {
            // Only the alarm asked. The accounts stay as they are, so that checkpoints do not move.
            if (timed && Stopwatch.GetTimestamp() >= _deadline)
            {
                Traps.Limit(WasmLimitKind.Time, "The time limit passed.");
            }

            Continue();
            return;
        }

        // The units the last slice did not cover.
        long owed = -_fuel;
        _sinceCheckpoint += _slice + owed;
        _fuel = 0;
        _slice = 0;
        bool spent = owed > _reserve;
        _reserve = spent ? 0 : _reserve - owed;

        // A checkpoint is due with the unit that goes past a multiple of the interval, however the work was cut
        // into slices: the same calls in every execution mode. One call for all the multiples one charge passes.
        if (_sinceCheckpoint > CheckpointInterval)
        {
            _sinceCheckpoint = ((_sinceCheckpoint - 1) % CheckpointInterval) + 1;
            ReportWork();
            Checkpoint?.Invoke();
        }

        if (timed && Stopwatch.GetTimestamp() >= _deadline)
        {
            Traps.Limit(WasmLimitKind.Time, "The time limit passed.");
        }

        if (spent)
        {
            Traps.Limit(WasmLimitKind.Work, "The work budget ran out.");
        }

        // Never past the next checkpoint.
        long slice = Math.Max(0, CheckpointInterval - _sinceCheckpoint);
        if (timed)
        {
            slice = Math.Min(slice, 1000);
        }

        if (Compiling)
        {
            // The next loop turn looks for a hot loop, and slices stay short enough for that to be often.
            slice = Math.Min(slice, SliceWhenCompiling);
            _attention = true;
        }

        slice = Math.Min(_reserve, slice);
        _slice = slice;
        _reserve -= slice;
        _fuel = slice;
    }

    // Fields, so that using them in the interpreter's loop needs no inlining.
    internal struct Frame
    {
        public WasmInstance Instance;
        public Instruction[] Code;
        public int Pc;
        public int Base;
    }
}

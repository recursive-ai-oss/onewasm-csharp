using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using RecursiveAI.OneWasm.Binary;
using RecursiveAI.OneWasm.Runtime;
using RecursiveAI.OneWasm.Runtime.Compiled;
using RecursiveAI.OneWasm.Runtime.Interpreter;

namespace RecursiveAI.OneWasm;

/// <content>The compiled tier: when to compile, and calls into and out of compiled code.</content>
public sealed partial class WasmStore
{
    // The most host stack compiled frames (and the interpreters they call) may take before further calls are
    // interpreted, which takes none. It is small beside any thread's stack, so that code which calls the host
    // from deep down finds about as much room in either tier.
    private const int HostStackBudget = 512 * 1024;

    // What an interpreter loop entered from compiled code takes.
    private const int InterpreterStackBytes = 1024;

    // The work between two looks for a hot loop, at most.
    private const int SliceWhenCompiling = 10_000;

    // Makes the interpreter's next loop turn call Turn.
    private volatile bool _attention;

    private int _hostStack;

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

    private bool Compiling =>
        RuntimeFeature.IsDynamicCodeSupported && RuntimeFeature.IsDynamicCodeCompiled
        && ExecutionMode != WasmExecutionMode.InterpreterOnly;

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
            int stack = _hostStack;
            EnsureHostStack();
            _hostStack = stack + InterpreterStackBytes;
            Run(instance, code, fp);
            _hostStack = stack;
        }
    }

    // Runs the function just entered at fp, if it has compiled code and the host stack allows.
    private bool TryRunCompiled(WasmFunction function, WasmInstance instance, FunctionCode code, int fp)
    {
        if (!Compiling)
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

    // Runs compiled code on behalf of the interpreter or the host, if TryRunCompiled would. An exception of this
    // store's that leaves it is given back instead of thrown, with the number of compiled frames it left: the
    // interpreter goes on looking for a handler below them. Compiled frames have none of their own.
    private bool TryCallCompiled(
        WasmFunction function, WasmInstance instance, FunctionCode code, int fp, out WasmThrownException? thrown, out int frames)
    {
        thrown = null;
        frames = 0;
        int depth = _depth;
        int stack = _hostStack;
        try
        {
            return TryRunCompiled(function, instance, code, fp);
        }
        catch (WasmThrownException error) when (error.Tag.Store == this)
        {
            thrown = error;
            frames = LeaveCompiled(depth, stack);
            return true;
        }
    }

    // Forgets the compiled frames an exception has left; depth counts the outermost of them.
    private int LeaveCompiled(int depth, int hostStack)
    {
        int frames = _depth - (depth - 1);
        _depth = depth - 1;
        _hostStack = hostStack;
        return frames;
    }

    private bool TryInvoke(CompiledBody body, WasmInstance instance, int fp)
    {
        int stack = _hostStack;
        if (stack + body.StackBytes > HostStackBudget || !RuntimeHelpers.TryEnsureSufficientExecutionStack())
        {
            return false;
        }

        _hostStack = stack + body.StackBytes;
        body.Method(this, instance, fp);
        _hostStack = stack;
        return true;
    }

    private CompiledBody? TierUp(WasmFunction function, WasmInstance instance, FunctionCode code)
    {
        Tiering tiering = code.Tiering;
        CompiledBody? body = tiering.Body;
        if (body is null)
        {
            if (tiering.Requested || (ExecutionMode != WasmExecutionMode.Eager && ++tiering.Calls < CallThreshold))
            {
                return null;
            }

            Request(instance.Module.Data, function.Index, code, -1);
            body = tiering.Body;
        }

        if (body is null || function.NotCompilable || !Adopt(instance, body))
        {
            function.NotCompilable |= body is not null;
            return null;
        }

        function.Compiled = body;
        return body;
    }

    // Charges an instance, once, for code it is about to use. A store at its limit keeps interpreting.
    private static bool Adopt(WasmInstance instance, CompiledBody body)
    {
        if (instance.CompiledBodies.Contains(body))
        {
            return true;
        }

        try
        {
            instance.CodeCharge.Grow(body.Bytes);
        }
        catch (WasmLimitException)
        {
            return false;
        }

        instance.CompiledBodies.Add(body);
        return true;
    }

    // A loop turn of the interpreter that needs more than counting. True when compiled code has taken the frame
    // over at the loop's header, the instruction at start, and run the function to its return or to an exception,
    // given back as by TryCallCompiled.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool Turn(
        WasmInstance instance, Instruction[] instructions, int start, int fp, out WasmThrownException? thrown, out int frames)
    {
        thrown = null;
        frames = 0;
        if (_fuel < 0 || _terminated)
        {
            Refill();
        }

        bool compiling = Compiling;
        _attention = compiling && CompileLoopsAtOnce;

        // Terminate may have set the flag just before it was cleared.
        Interlocked.MemoryBarrier();
        if (_terminated)
        {
            Refill();
        }

        if (!compiling || !ByInstructions.TryGetValue(instructions, out FunctionCode? code))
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
            thrown = error;
            frames = LeaveCompiled(depth, stack);
            return true;
        }
    }

    private bool TryEnterLoop(WasmInstance instance, FunctionCode code, int start, int fp)
    {
        Tiering tiering = code.Tiering;
        int loop = Array.IndexOf(code.LoopStarts, start);

        // One look may be chance; compiling waits for a second.
        if (loop < 0 || (++tiering.LoopTurnsSeen < 2 && !CompileLoopsAtOnce))
        {
            return false;
        }

        CompiledBody?[] loops = tiering.Loops ?? Interlocked.CompareExchange(
            ref tiering.Loops, new CompiledBody?[code.LoopStarts.Length], null) ?? tiering.Loops;
        bool[] requested = tiering.LoopsRequested ?? Interlocked.CompareExchange(
            ref tiering.LoopsRequested, new bool[code.LoopStarts.Length], null) ?? tiering.LoopsRequested;
        CompiledBody? body = Volatile.Read(ref loops[loop]);
        if (body is null)
        {
            if (!requested[loop])
            {
                Request(instance.Module.Data, code.FunctionIndex, code, loop);
                body = Volatile.Read(ref loops[loop]);
            }

            if (body is null)
            {
                return false;
            }
        }

        return Adopt(instance, body) && TryInvoke(body, instance, fp);
    }

    // Compiles the function, from its start (loop -1) or from a loop header.
    private void Request(ModuleData module, int functionIndex, FunctionCode code, int loop)
    {
        if (loop < 0)
        {
            code.Tiering.Requested = true;
        }
        else
        {
            code.Tiering.LoopsRequested![loop] = true;
        }

        // Checked again here for the analysis of trimmed and native builds.
        if (!RuntimeFeature.IsDynamicCodeSupported)
        {
            return;
        }

        if (CompileInBackground && ExecutionMode != WasmExecutionMode.Eager)
        {
            CompileQueue.Add(() =>
            {
                if (RuntimeFeature.IsDynamicCodeSupported)
                {
                    Compile(module, functionIndex, code, loop);
                }
            });
        }
        else
        {
            Compile(module, functionIndex, code, loop);
        }
    }

    [RequiresDynamicCode("Emits IL.")]
    private static void Compile(ModuleData module, int functionIndex, FunctionCode code, int loop)
    {
        try
        {
            CompiledBody? body = IlCompiler.Compile(module, functionIndex, code, loop);
            if (loop < 0)
            {
                code.Tiering.Body = body;
            }
            else
            {
                Volatile.Write(ref code.Tiering.Loops![loop], body);
            }
        }
        // Whatever goes wrong, the function still runs: interpreted. On a background thread an exception would
        // also end the process.
        catch (Exception) when (!ThrowOnCompileFailure)
        {
        }
    }

    // What follows is called by compiled code.

    private void CallDirect(WasmInstance instance, int function, int fp) => Dispatch(instance.Functions[function], instance, fp);

    private void CallTable(WasmInstance instance, int table, int element, int type, int fp) =>
        Dispatch(IndirectCallee(instance, table, (uint)element, type), instance, fp);

    private void BulkCompiled(WasmInstance instance, Op op, int a, int b, int c, int fp)
    {
        var instruction = new Instruction { Op = op, A = a, B = b, C = c };
        Bulk(instance, in instruction, fp);
    }
}

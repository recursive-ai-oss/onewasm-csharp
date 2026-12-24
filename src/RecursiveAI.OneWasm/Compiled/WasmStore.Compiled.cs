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

    private int _hostStack;

    /// <summary>How code is run; default <see cref="WasmCompilation.Auto"/>. It applies to calls made after it is set.</summary>
    public WasmCompilation Compilation { get; set; } = DefaultCompilation;

    // What tests set to run every test through compiled code.
    internal static WasmCompilation DefaultCompilation { get; set; }

    // Tests set this so that a fault in the compiler is seen; otherwise the function just stays interpreted.
    internal static bool ThrowOnCompileFailure { get; set; }

    // Calls of a function, and turns of its loops, before it is compiled under Auto.
    internal int CallThreshold { get; set; } = DefaultCallThreshold;

    internal int LoopThreshold { get; set; } = DefaultLoopThreshold;

    internal bool CompileInBackground { get; set; } = DefaultCompileInBackground;

    internal static int DefaultCallThreshold { get; set; } = 500;

    internal static int DefaultLoopThreshold { get; set; } = 5_000;

    internal static bool DefaultCompileInBackground { get; set; } = true;

    private bool Compiling =>
        RuntimeFeature.IsDynamicCodeSupported && RuntimeFeature.IsDynamicCodeCompiled
        && Compilation != WasmCompilation.InterpreterOnly;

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
            if (tiering.Requested || (Compilation != WasmCompilation.Eager && ++tiering.Calls < CallThreshold))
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

    // Called by the interpreter on a turn of a loop whose header is the instruction at start, once the function
    // has had enough turns. Compiled code takes the frame over and runs it to the function's return.
    private bool TryEnterLoop(WasmInstance instance, FunctionCode code, int start, int fp)
    {
        code.LoopCountdown = LoopThreshold;
        if (!Compiling)
        {
            return false;
        }

        int loop = Array.IndexOf(code.LoopStarts, start);
        if (loop < 0)
        {
            return false;
        }

        Tiering tiering = code.Tiering;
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

        if (CompileInBackground && Compilation != WasmCompilation.Eager)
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

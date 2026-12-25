using System.Runtime.CompilerServices;
using RecursiveAI.OneWasm.Binary;
using RecursiveAI.OneWasm.Validation;

namespace RecursiveAI.OneWasm.Runtime.Compiled;

/// <summary>
/// Which functions of an instance can be among the callers when a call pauses. The others may run compiled under
/// a pausable call. A function may pause if it calls through a table or a reference, calls an import that may, or
/// calls a function that may. An import may if it is a suspending host function or comes from WebAssembly.
/// Compiled code calls other compiled code directly without asking again. That is sound because the functions
/// which may not pause call only each other and imports that cannot, and never through a table or a reference:
/// whatever is added that calls must be seen here.
/// </summary>
internal static class PauseAnalysis
{
    // Above this much code nothing is analyzed. The analysis costs time and passing memory in proportion, neither
    // of them counted: at the worst one entry of 8 bytes for every 2 bytes of code, about 100 MB with the list's
    // growth.
    internal const int MaxCodeBytes = 16 << 20;

    // Answers kept for a module, one for each way its imports were bound. An instance bound in yet another way
    // is not analyzed, so that a module is never walked more than this often.
    private const int MaxBindings = 4;

    private static readonly ConditionalWeakTable<ModuleData, List<(bool[] Imports, bool[] Result, int Polls)>> Known = [];

    /// <summary>
    /// For each function of the module's index space whether it may pause, or null when all of them may.
    /// </summary>
    /// <param name="module">The module.</param>
    /// <param name="imports">For each imported function whether it may pause.</param>
    /// <param name="poll">
    /// Called every so often and may throw to stop, which leaves nothing behind. It is called as often when the
    /// answer is already known, so that what a host sees does not depend on what is cached.
    /// </param>
    public static bool[]? Of(ModuleData module, bool[] imports, Action poll)
    {
        long size = 0;
        foreach (ByteRange body in module.Bodies)
        {
            size += body.Length;
        }

        List<(bool[] Imports, bool[] Result, int Polls)> known = Known.GetValue(module, static _ => []);
        bool[]? result = null;
        int polls = 0;
        lock (known)
        {
            int found = Find(known, imports);
            if (found >= 0)
            {
                (_, result, polls) = known[found];
            }
            else if (known.Count == MaxBindings || size > MaxCodeBytes)
            {
                return null;
            }
        }

        if (result is not null)
        {
            for (int i = 0; i < polls; i++)
            {
                poll();
            }

            return result;
        }

        // Not under the lock: a store waiting for another's walk could not be stopped, and the poll is the host's.
        result = Analyze(module, imports, () =>
        {
            polls++;
            poll();
        });
        lock (known)
        {
            if (known.Count < MaxBindings && Find(known, imports) < 0)
            {
                known.Add((imports, result, polls));
            }
        }

        return result;
    }

    private static int Find(List<(bool[] Imports, bool[] Result, int Polls)> known, bool[] imports) =>
        known.FindIndex(entry => entry.Imports.AsSpan().SequenceEqual(imports));

    private static bool[] Analyze(ModuleData module, bool[] imports, Action poll)
    {
        int imported = imports.Length;
        var mayPause = new bool[imported + module.Bodies.Length];
        imports.CopyTo(mayPause, 0);

        // The calls, reversed: for each callee a chain of its callers. A caller is entered once for a callee.
        var last = new int[mayPause.Length];
        last.AsSpan().Fill(-1);
        var calls = new List<(int Caller, int Next)>();
        var found = new Stack<int>();
        var sink = new CallSink { Callees = [] };
        var walker = new CodeWalker(module);
        for (int function = imported; function < mayPause.Length; function++)
        {
            sink.Callees.Clear();
            sink.Anywhere = false;
            walker.Body(function, ref sink, default, poll);
            mayPause[function] = sink.Anywhere;
            foreach (int callee in sink.Callees)
            {
                if (last[callee] < 0 || calls[last[callee]].Caller != function)
                {
                    calls.Add((function, last[callee]));
                    last[callee] = calls.Count - 1;
                }
            }
        }

        for (int function = 0; function < mayPause.Length; function++)
        {
            if (mayPause[function])
            {
                found.Push(function);
            }
        }

        while (found.TryPop(out int callee))
        {
            for (int call = last[callee]; call >= 0; call = calls[call].Next)
            {
                walker.Count(CodeWalker.ItemSteps);
                int caller = calls[call].Caller;
                if (!mayPause[caller])
                {
                    mayPause[caller] = true;
                    found.Push(caller);
                }
            }
        }

        return mayPause;
    }

    // Notes what a body calls.
    private struct CallSink : IBodySink
    {
        public static bool ReadsLocals => false;

        public List<int> Callees;

        // It calls through a table or a reference, which can lead anywhere.
        public bool Anywhere;

        public void Instruction(in InstructionInfo instruction)
        {
            switch (instruction.Opcode)
            {
                case Opcode.Call or Opcode.ReturnCall:
                    Callees.Add(instruction.Index);
                    break;
                case Opcode.CallIndirect or Opcode.ReturnCallIndirect or Opcode.CallRef or Opcode.ReturnCallRef:
                    Anywhere = true;
                    break;
            }
        }

        public readonly void BeginBody(in BodyInfo body)
        {
        }

        public readonly void Block(in BlockInfo block)
        {
        }

        public readonly void Loop(in BlockInfo block)
        {
        }

        public readonly void If(in BlockInfo block)
        {
        }

        public readonly void Else(in BlockInfo block)
        {
        }

        public readonly void End(in BlockInfo block)
        {
        }

        public readonly void Branch(in BranchInfo branch)
        {
        }

        public readonly void BranchIf(int conditionSlot, in BranchInfo branch)
        {
        }

        public readonly void BranchTable(int selectorSlot, int targetCount)
        {
        }

        public readonly void BranchTableTarget(int index, in BranchInfo branch)
        {
        }

        public readonly void EndBody(int frameSlots)
        {
        }

        public readonly void Try(in BlockInfo block)
        {
        }

        public readonly void CatchClause(in CatchInfo clause)
        {
        }

        public readonly void TryTable(in BlockInfo block)
        {
        }

        public readonly void Catch(in BlockInfo block, int tagIndex, ReadOnlySpan<WasmValueType> values)
        {
        }

        public readonly void Delegate(in BlockInfo block, int targetDepth)
        {
        }
    }
}

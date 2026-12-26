using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.InteropServices;

namespace RecursiveAI.OneWasm.Runtime.Compiled;

// The frame of a method the .NET compiler does not optimise. It inlines nothing, keeps no local in a register and
// shares no subexpression, so what a frame holds is the method's locals and the temporaries the compiler makes while
// it reads the IL and lowers it. Those are bounded here by construction, not by a sample of frames:
//
// - Every value an instruction makes is at once stored: by the next instruction, where that takes it alone and ends
//   the statement (a store to a local, or a branch), and otherwise to a local that is loaded in its place. So under
//   anything the IL stack only ever holds arguments, locals and constants. No statement leaves anything under it,
//   or takes anything, that the compiler would have to put in a temporary of its own (.NET 10.0: impSpillSideEffects, impSpillLclRefs,
//   impSpillStackEnsure and fgMorphArgs make temporaries for trees with effects, never for unaliased locals and
//   constants).
// - No block starts with a value on the stack (.NET 10.0: impGetSpillTmpBase makes temporaries only for those).
// - What still makes temporaries is counted where it is emitted: a switch and an unsigned division (.NET 10.0:
//   lowering may copy their operand), and a struct, which for compiled code is a vector, passed to or returned by
//   a call or returned by the method (.NET 10.0: a copy or a return buffer, never shared when unoptimised).
// - Anything else, an instruction not listed in Follow included, ends the claim (Followed).
//
// A fixed part covers what does not grow with the method: saved registers, the outgoing argument area, the spill
// temporaries, which number as many as are live at once and here are few (.NET 10.0: LinearScan preallocates the
// most concurrent spills), and the one return block's value.
internal sealed partial class Emitter
{
    // The fixed part; bytes for each parameter, which may have a home of its size; and the bytes of one temporary,
    // of which a division or a switch counts two and a vector, with what aligns it, four.
    private const int UnoptimisedBase = 4096;
    private const int PerParameter = 32;
    private const int PerTemporary = 8;
    private const int PerCopy = 2;
    private const int PerStruct = 4;

    // .NET 10.0 does not optimise a method with more than 60,000 bytes of IL, 20,000 instructions or 8,000 loads and
    // stores of locals and arguments (compSetOptimizationLevel; it has further limits, on blocks and locals, that
    // are not used here). These are past each by a tenth.
    private const int IlBytesPast = 66_000;
    private const int InstructionsPast = 22_000;
    internal const int LocalReferencesPast = 8_800;

    /// <summary>
    /// Whether the .NET compiler this runs on is the one these facts were read from. Its limits are not a promise, so
    /// another version, runtime or processor keeps to the bound for optimised code.
    /// </summary>
    public static bool KnowsUnoptimisedFrames { get; } =
        Environment.Version.Major == 10
        && RuntimeInformation.ProcessArchitecture is Architecture.X64 or Architecture.Arm64
        && (OperatingSystem.IsWindows() || OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        && Type.GetType("Mono.Runtime") is null;

    private readonly Type[] _parameters = [];
    private readonly Type _result = typeof(void);

    // The types on the IL stack, when emitting for unoptimised code; null otherwise.
    private readonly List<Type>? _stack;
    private readonly Dictionary<(int Depth, Type Type), LocalBuilder> _kept = [];
    private int _temporaries;

    // The type of a value just made and still on the stack; what comes next says whether it needs a local.
    private Type? _made;
    private bool _lost;

    private int _instructions;
    private int _localReferences;

    /// <summary>Whether every instruction so far was one the bound for unoptimised code knows.</summary>
    public bool Followed => !_lost;

    /// <summary>Whether the method so far is past what the .NET compiler optimises.</summary>
    public bool CertainlyUnoptimised =>
        _il.ILOffset > IlBytesPast || _instructions > InstructionsPast || _localReferences > LocalReferencesPast;

    private long UnoptimisedFrameBound =>
        UnoptimisedBase + ((long)PerLocal * _locals) + ((long)PerParameter * _parameters.Length)
        + ((long)PerTemporary * _temporaries);

    private void Tally(OpCode code)
    {
        _instructions++;
        if (code == OpCodes.Ldarg || code == OpCodes.Ldloc || code == OpCodes.Stloc)
        {
            _localReferences++;
        }
    }

    // Keeps account of the IL stack after an instruction, and takes what it made off the stack into a local.
    private void Follow(OpCode code, object? operand)
    {
        if (_stack is null || _lost)
        {
            return;
        }

        if (code == OpCodes.Ldarg)
        {
            _stack.Add(_parameters[(short)operand!]);
        }
        else if (code == OpCodes.Ldloc)
        {
            _stack.Add(((LocalBuilder)operand!).LocalType);
        }
        else if (code == OpCodes.Ldloca)
        {
            // An address, which costs no more than a constant.
            _stack.Add(((LocalBuilder)operand!).LocalType.MakeByRefType());
        }
        else if (code == OpCodes.Ldc_I4)
        {
            _stack.Add(typeof(int));
        }
        else if (code == OpCodes.Ldc_I8)
        {
            _stack.Add(typeof(long));
        }
        else if (code == OpCodes.Ldc_R4)
        {
            _stack.Add(typeof(float));
        }
        else if (code == OpCodes.Ldc_R8)
        {
            _stack.Add(typeof(double));
        }
        else if (code == OpCodes.Ldnull)
        {
            _stack.Add(typeof(object));
        }
        else if (code == OpCodes.Ldfld)
        {
            Make(1, ((FieldInfo)operand!).FieldType);
        }
        else if (code == OpCodes.Isinst)
        {
            Make(1, (Type)operand!);
        }
        else if (code == OpCodes.Ldlen)
        {
            Make(1, typeof(nint));
        }
        else if (code == OpCodes.Conv_I4)
        {
            Make(1, typeof(int));
        }
        else if (code == OpCodes.Conv_I8 || code == OpCodes.Conv_U8)
        {
            Make(1, typeof(long));
        }
        else if (code == OpCodes.Ceq || code == OpCodes.Cgt || code == OpCodes.Cgt_Un
            || code == OpCodes.Clt || code == OpCodes.Clt_Un)
        {
            Make(2, typeof(int));
        }
        else if (code == OpCodes.Add || code == OpCodes.Sub || code == OpCodes.Mul || code == OpCodes.And
            || code == OpCodes.Or || code == OpCodes.Xor || code == OpCodes.Shl || code == OpCodes.Shr
            || code == OpCodes.Shr_Un || code == OpCodes.Div_Un)
        {
            _temporaries += code == OpCodes.Div_Un ? PerCopy : 0;
            Make(2, Under(2));
        }
        else if (code == OpCodes.Ldelem_I8)
        {
            Make(2, typeof(long));
        }
        else if (code == OpCodes.Ldelem_Ref)
        {
            Make(2, Under(2).GetElementType() ?? typeof(object));
        }
        else if (code == OpCodes.Stloc || code == OpCodes.Brtrue || code == OpCodes.Brfalse)
        {
            Take(1, leavesNothing: true);
        }
        else if (code == OpCodes.Switch)
        {
            _temporaries += PerCopy;
            Take(1, leavesNothing: true);
        }
        else if (code == OpCodes.Stfld)
        {
            Take(2, leavesNothing: true);
        }
        else if (code == OpCodes.Stelem_I8 || code == OpCodes.Stelem_Ref)
        {
            Take(3, leavesNothing: true);
        }
        else if (code == OpCodes.Br)
        {
            Take(0, leavesNothing: true);
        }
        else if (code == OpCodes.Ret)
        {
            Count(_result);
            Take(_result == typeof(void) ? 0 : 1, leavesNothing: true);
        }
        else if (code == OpCodes.Call || code == OpCodes.Callvirt)
        {
            var method = (MethodInfo)operand!;
            ParameterInfo[] parameters = method.GetParameters();
            foreach (ParameterInfo parameter in parameters)
            {
                Count(parameter.ParameterType);
            }

            int taken = parameters.Length + (method.IsStatic ? 0 : 1);
            if (method.ReturnType == typeof(void))
            {
                Take(taken, leavesNothing: true);
            }
            else
            {
                Count(method.ReturnType);
                Make(taken, method.ReturnType);
            }
        }
        else
        {
            _lost = true;
        }
    }

    // A struct that crosses a call costs temporaries.
    private void Count(Type type)
    {
        if (type != typeof(void) && type.IsValueType && !type.IsPrimitive && !type.IsEnum)
        {
            _temporaries += PerStruct;
        }
    }

    // The type of the value so far below the top, counting from 1.
    private Type Under(int depth) => _stack!.Count >= depth ? _stack[^depth] : typeof(object);

    private void Take(int count, bool leavesNothing)
    {
        if (_stack!.Count < count || (leavesNothing && _stack.Count != count))
        {
            _lost = true;
            _stack.Clear();
            return;
        }

        _stack.RemoveRange(_stack.Count - count, count);
    }

    // An instruction that took some values and made one.
    private void Make(int taken, Type made)
    {
        Take(taken, leavesNothing: false);
        if (!_lost)
        {
            _stack!.Add(made);
            _made = made;
        }
    }

    // Before an instruction: a value just made goes to the local for its depth and type, which nothing under it refers
    // to, and the local is loaded in its place. Not when the instruction stores or tests it with nothing under it,
    // which is a statement of its own as it is.
    private void Keep(OpCode next)
    {
        if (_made is not { } made)
        {
            return;
        }

        _made = null;
        int depth = _stack!.Count - 1;
        if (depth == 0 && (next == OpCodes.Stloc || next == OpCodes.Brtrue || next == OpCodes.Brfalse))
        {
            return;
        }

        if (!_kept.TryGetValue((depth, made), out LocalBuilder? local))
        {
            _kept.Add((depth, made), local = DeclareLocal(made));
        }

        Weigh(OpCodes.Stloc);
        _il.Emit(OpCodes.Stloc, local);
        Weigh(OpCodes.Ldloc);
        _il.Emit(OpCodes.Ldloc, local);
    }
}

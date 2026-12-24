using System.Reflection;
using System.Reflection.Emit;

namespace RecursiveAI.OneWasm.Runtime.Compiled;

/// <summary>
/// The one way IL and locals get into a compiled method, so that the bound on its frame follows from all that
/// was emitted and not from a list of the cases someone thought of. The .NET compiler does not say how large a
/// frame will be. It makes one from the locals and from temporaries: most around calls, for arguments it spills
/// and for what inlined methods hold, some around loads and stores through a reference. Each instruction weighs
/// by what it is, and one that is not listed weighs as a call does. StackTests reads real frames from the .NET
/// compiler and holds them to this bound.
/// </summary>
internal sealed class Emitter(DynamicMethod method)
{
    // Bytes of frame for the frame's fixed parts, a local, a call, an instruction that goes through a reference,
    // and each InstructionsPerByte of those that only move values or compute.
    private const int Base = 256;
    private const int PerLocal = 8;
    private const int PerCall = 24;
    private const int PerAccess = 4;
    private const int InstructionsPerByte = 8;

    private readonly ILGenerator _il = method.GetILGenerator();
    private int _locals;
    private int _calls;
    private int _accesses;
    private int _moves;

    public int ILOffset => _il.ILOffset;

    /// <summary>What the frame of the method so far may come to, once compiled.</summary>
    public long FrameBytes =>
        Base + ((long)PerLocal * _locals) + ((long)PerCall * _calls) + ((long)PerAccess * _accesses)
        + (_moves / InstructionsPerByte);

    public LocalBuilder DeclareLocal(Type type)
    {
        _locals++;
        return _il.DeclareLocal(type);
    }

    public Label DefineLabel() => _il.DefineLabel();

    public void MarkLabel(Label label) => _il.MarkLabel(label);

    public void Emit(OpCode code)
    {
        Weigh(code);
        _il.Emit(code);
    }

    public void Emit(OpCode code, short value)
    {
        Weigh(code);
        _il.Emit(code, value);
    }

    public void Emit(OpCode code, int value)
    {
        Weigh(code);
        _il.Emit(code, value);
    }

    public void Emit(OpCode code, long value)
    {
        Weigh(code);
        _il.Emit(code, value);
    }

    public void Emit(OpCode code, float value)
    {
        Weigh(code);
        _il.Emit(code, value);
    }

    public void Emit(OpCode code, double value)
    {
        Weigh(code);
        _il.Emit(code, value);
    }

    public void Emit(OpCode code, Label label)
    {
        Weigh(code);
        _il.Emit(code, label);
    }

    public void Emit(OpCode code, Label[] labels)
    {
        Weigh(code);
        _il.Emit(code, labels);
    }

    public void Emit(OpCode code, LocalBuilder local)
    {
        Weigh(code);
        _il.Emit(code, local);
    }

    public void Emit(OpCode code, FieldInfo field)
    {
        Weigh(code);
        _il.Emit(code, field);
    }

    public void Emit(OpCode code, MethodInfo method)
    {
        Weigh(code);
        _il.Emit(code, method);
    }

    public void Emit(OpCode code, Type type)
    {
        Weigh(code);
        _il.Emit(code, type);
    }

    private void Weigh(OpCode code)
    {
        if (code == OpCodes.Ldfld || code == OpCodes.Stfld || code == OpCodes.Ldlen || code == OpCodes.Isinst
            || code == OpCodes.Ldelem_I8 || code == OpCodes.Ldelem_Ref
            || code == OpCodes.Stelem_I8 || code == OpCodes.Stelem_Ref)
        {
            _accesses++;
        }
        else if (code.FlowControl is FlowControl.Branch or FlowControl.Cond_Branch or FlowControl.Return
            || code == OpCodes.Ldarg || code == OpCodes.Ldloc || code == OpCodes.Stloc || code == OpCodes.Ldnull
            || code == OpCodes.Ldc_I4 || code == OpCodes.Ldc_I8 || code == OpCodes.Ldc_R4 || code == OpCodes.Ldc_R8
            || code == OpCodes.Add || code == OpCodes.Sub || code == OpCodes.Mul || code == OpCodes.Div_Un
            || code == OpCodes.And || code == OpCodes.Or || code == OpCodes.Xor
            || code == OpCodes.Shl || code == OpCodes.Shr || code == OpCodes.Shr_Un
            || code == OpCodes.Ceq || code == OpCodes.Cgt || code == OpCodes.Cgt_Un
            || code == OpCodes.Clt || code == OpCodes.Clt_Un
            || code == OpCodes.Conv_I4 || code == OpCodes.Conv_I8 || code == OpCodes.Conv_U8)
        {
            _moves++;
        }
        else
        {
            _calls++;
        }
    }
}

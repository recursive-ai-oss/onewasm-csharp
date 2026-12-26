using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.Intrinsics;
using RecursiveAI.OneWasm.Vectors;

namespace RecursiveAI.OneWasm.Runtime.Compiled;

/// <summary>
/// The one way IL and locals get into a compiled method, so that what is said of its frame follows from all that
/// was emitted. The .NET compiler does not say how large a frame will be: it makes one from the locals and from
/// temporaries of its own, and no list of weights has foreseen them all. So there are two figures, for two uses.
/// <see cref="SimpleFigure"/> knows no kinds of instruction and is generous to all of them; only a function for
/// which it is small may be called without a look at the thread's stack. <see cref="FrameBound"/> weighs by kind
/// and is closer; it only says which functions are compiled at all, with much room between that limit and what a
/// look finds free, and every function it decides for is looked at on every call. A test reads real frames from
/// the .NET compiler and holds them to both.
/// <para>A method the .NET compiler is certain not to optimise has a third figure in place of the bound: see
/// Emitter.Unoptimised.cs.</para>
/// </summary>
internal sealed partial class Emitter
{
    // Bytes of the simple figure for each instruction, local and target of a switch: several times what the
    // costliest of them has been seen to take, spread over the instructions that make it up.
    private const int PerItem = 16;

    // Bytes of frame for the frame's fixed parts and, in the bound, for a local, a call (a switch too, which gets a
    // temporary), an instruction that goes through a reference, and each InstructionsPerByte of those that only move
    // values or compute.
    private const int Base = 256;
    private const int PerLocal = 8;
    private const int PerCall = 24;
    private const int PerAccess = 4;
    private const int InstructionsPerByte = 8;

    // A vector is 16 bytes and may need as many again to be aligned or spilled, so its local counts as several of
    // the others. A computation on vectors can leave more temporaries behind than other methods when inlined, so a
    // call of one counts twice.
    private const int VectorLocalUnits = 4;
    private const int VectorCallUnits = 2;

    // A span is an address and a length.
    private const int SpanLocalUnits = 2;

    private readonly ILGenerator _il;
    private int _locals;
    private int _calls;
    private int _accesses;
    private int _moves;
    private int _items;

    /// <param name="method">The method to emit into.</param>
    /// <param name="unoptimised">
    /// The method's parameter types, to emit for the .NET compiler's unoptimised mode; null otherwise.
    /// </param>
    public Emitter(DynamicMethod method, Type[]? unoptimised = null)
    {
        _il = method.GetILGenerator();
        if (unoptimised is not null)
        {
            _parameters = unoptimised;
            _result = method.ReturnType;
            _stack = [];
        }
    }

    public int ILOffset => _il.ILOffset;

    /// <summary>Whether the method holds vectors or computes with them.</summary>
    public bool UsesVectors { get; private set; }

    /// <summary>The figure for the method so far that counts everything alike.</summary>
    public long SimpleFigure => Base + ((long)PerItem * _items);

    /// <summary>What the frame of the method so far may come to, once compiled, weighed by kind.</summary>
    public long FrameBound => _stack is not null
        ? UnoptimisedFrameBound
        : Base + ((long)PerLocal * _locals) + ((long)PerCall * _calls) + ((long)PerAccess * _accesses)
          + (_moves / InstructionsPerByte);

    public LocalBuilder DeclareLocal(Type type)
    {
        // A vector's local counts as several of the others in both figures.
        int units = type == typeof(Vector128<byte>) ? VectorLocalUnits : type == typeof(Span<byte>) ? SpanLocalUnits : 1;
        UsesVectors |= type == typeof(Vector128<byte>);
        _locals += units;
        _items += units;
        return _il.DeclareLocal(type);
    }

    public Label DefineLabel() => _il.DefineLabel();

    public void MarkLabel(Label label)
    {
        // Nothing may fall into a block with a value on the stack.
        _lost |= _stack is { Count: > 0 };
        _il.MarkLabel(label);
    }

    public void Emit(OpCode code)
    {
        Weigh(code);
        _il.Emit(code);
        Follow(code, null);
    }

    public void Emit(OpCode code, short value)
    {
        Weigh(code);
        _il.Emit(code, value);
        Follow(code, value);
    }

    public void Emit(OpCode code, int value)
    {
        Weigh(code);
        _il.Emit(code, value);
        Follow(code, null);
    }

    public void Emit(OpCode code, long value)
    {
        Weigh(code);
        _il.Emit(code, value);
        Follow(code, null);
    }

    public void Emit(OpCode code, float value)
    {
        Weigh(code);
        _il.Emit(code, value);
        Follow(code, null);
    }

    public void Emit(OpCode code, double value)
    {
        Weigh(code);
        _il.Emit(code, value);
        Follow(code, null);
    }

    public void Emit(OpCode code, Label label)
    {
        Weigh(code);
        _il.Emit(code, label);
        Follow(code, null);
    }

    public void Emit(OpCode code, Label[] labels)
    {
        Weigh(code);
        _items += labels.Length;
        _il.Emit(code, labels);
        Follow(code, null);
    }

    public void Emit(OpCode code, LocalBuilder local)
    {
        Weigh(code);
        _il.Emit(code, local);
        Follow(code, local);
    }

    public void Emit(OpCode code, FieldInfo field)
    {
        Weigh(code);
        _il.Emit(code, field);
        Follow(code, field);
    }

    public void Emit(OpCode code, MethodInfo method)
    {
        Weigh(code);
        if (method.DeclaringType == typeof(VectorMath))
        {
            UsesVectors = true;
            _calls += VectorCallUnits - 1;
        }

        UsesVectors |= method.DeclaringType == typeof(VectorOperations);
        if (method.DeclaringType == typeof(Operations) && method.Name == nameof(Operations.View))
        {
            // Inlined to reading fields, after every call and in every loop's block: weighed as a read of one.
            _calls--;
            _accesses++;
        }

        _il.Emit(code, method);
        Follow(code, method);
    }

    public void Emit(OpCode code, Type type)
    {
        Weigh(code);
        _il.Emit(code, type);
        Follow(code, type);
    }

    private void Weigh(OpCode code)
    {
        Keep(code);
        _items++;
        Tally(code);
        if (code == OpCodes.Ldfld || code == OpCodes.Stfld || code == OpCodes.Ldlen || code == OpCodes.Isinst
            || code == OpCodes.Ldelem_I8 || code == OpCodes.Ldelem_Ref
            || code == OpCodes.Stelem_I8 || code == OpCodes.Stelem_Ref)
        {
            _accesses++;
        }
        else if ((code.FlowControl is FlowControl.Branch or FlowControl.Cond_Branch or FlowControl.Return && code != OpCodes.Switch)
            || code == OpCodes.Ldarg || code == OpCodes.Ldloc || code == OpCodes.Ldloca || code == OpCodes.Stloc || code == OpCodes.Ldnull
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

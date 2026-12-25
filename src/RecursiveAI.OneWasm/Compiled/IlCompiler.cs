using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.Intrinsics;
using RecursiveAI.OneWasm.Binary;
using RecursiveAI.OneWasm.Runtime.Interpreter;
using RecursiveAI.OneWasm.Validation;

namespace RecursiveAI.OneWasm.Runtime.Compiled;

/// <summary>
/// Turns what the decoder reports into the IL of one <see cref="DynamicMethod"/>. Every WebAssembly local is an
/// IL local, and so is every operand slot, one for each type it has held, and the JIT allocates registers across
/// them. Between instructions an operand can be left elsewhere, to keep the IL small (see <see cref="Flush"/>). The frame's slots are used only to take the
/// arguments, to call, to return, and to hold what a loop has while the store does its own work.
/// </summary>
[RequiresDynamicCode("Emits IL.")]
internal sealed partial class IlCompiler
{
    // Past these a function stays interpreted: the .NET compiler's time grows faster than the function, and
    // a frame with thousands of locals would use much of the host stack.
    private const int MaxBodyBytes = 32 * 1024;
    private const int MaxFrameSlots = 512;

    // A function whose frame may be larger than this by the bound stays interpreted. Real frames measured are at
    // most three quarters of the bound, so at this limit one takes some 48 KB of the 128 KB a look at the thread's
    // stack finds free (see WasmStore on the host stack). Two of them fit after one look, as happens when a function
    // without a direct method, looked at before its frame is made, calls another large one, and room is left for a
    // host function, a trap and the throwing of it.
    private static readonly int MaxFrameBytes = Environment.Is64BitProcess ? 64 * 1024 : 32 * 1024;

    // What the bound may grow by for each value moved out of line (see EmitDueBlocks), and for the block itself.
    private const int MovedFrameBytes = 128;
    private const int DueFrameBytes = 80;

    // The most values moved around the store's own work (see EmitDueBlocks) by one loop, which a loop with more
    // would gain little from, and by all the loops of a function; the most IL one value takes to move, and a
    // block that moves none; and the most the entry of a direct method takes.
    private const int MaxMovedPerLoop = 24;
    private const int MaxMovedPerFunction = 96;
    private const int MovedBytes = 64;
    private const int DueBytes = 48;
    private const int EntryBytes = 512;

    // What the delegate types of .NET hold besides the store, the instance and the frame.
    private const int MaxDirectParameters = 13;

    private const BindingFlags Members = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

    private static readonly Dictionary<Opcode, (MethodInfo Method, WasmValueType[] Parameters, WasmValueType Result)> Calls = MakeCalls();

    // Delegate types by the number of WebAssembly parameters.
    private static readonly Type[] Functions =
    [
        typeof(Func<,,,>), typeof(Func<,,,,>), typeof(Func<,,,,,>), typeof(Func<,,,,,,>), typeof(Func<,,,,,,,>),
        typeof(Func<,,,,,,,,>), typeof(Func<,,,,,,,,,>), typeof(Func<,,,,,,,,,,>), typeof(Func<,,,,,,,,,,,>),
        typeof(Func<,,,,,,,,,,,,>), typeof(Func<,,,,,,,,,,,,,>), typeof(Func<,,,,,,,,,,,,,,>),
        typeof(Func<,,,,,,,,,,,,,,,>), typeof(Func<,,,,,,,,,,,,,,,,>),
    ];

    private static readonly Type[] Actions =
    [
        typeof(Action<,,>), typeof(Action<,,,>), typeof(Action<,,,,>), typeof(Action<,,,,,>), typeof(Action<,,,,,,>),
        typeof(Action<,,,,,,,>), typeof(Action<,,,,,,,,>), typeof(Action<,,,,,,,,,>), typeof(Action<,,,,,,,,,,>),
        typeof(Action<,,,,,,,,,,,>), typeof(Action<,,,,,,,,,,,,>), typeof(Action<,,,,,,,,,,,,,>),
        typeof(Action<,,,,,,,,,,,,,,>), typeof(Action<,,,,,,,,,,,,,,,>),
    ];

    private readonly ModuleData _module;
    private readonly int _functionIndex;
    private readonly FunctionCode _code;
    private readonly WasmFunctionType _signature;
    private readonly Type? _delegateType;
    private readonly Type _result;
    private int _first;
    private LocalBuilder? _zero;
    private LocalBuilder? _returned;
    private Label? _exit;
    // What direct methods are closed over, and ignore.
    private static readonly object Closure = new();

    // What a direct method tells the store its frame may come to: known from emitting it once before.
    private readonly int _stackBytes;
    private readonly Dictionary<Type, LocalBuilder> _callees = [];
    private readonly DynamicMethod _method;
    private Emitter _il;
    private readonly int _loop;
    private readonly int _maxIl;
    private readonly bool _hasMemory;

    // The type each operand slot holds, as of the instruction being translated.
    private readonly WasmValueType[] _types;
    private readonly Dictionary<(int Slot, Type Type), LocalBuilder> _operands = [];
    private readonly LocalBuilder? _memory;

    // Where the operands are that have not reached their locals. One that is a local's value or a constant has no IL
    // yet; _lazy lists those slots, lowest first. At most one result is still on the IL stack, at _onStack.
    private readonly Pending[] _pending;
    private readonly ulong[] _pendingValue;
    private readonly List<int> _lazy = [];
    private int _onStack = -1;

    private LocalBuilder[] _locals = [];
    private WasmValueType[] _localTypes = [];
    private int[] _localSlots = [];
    private int _operandBase;
    private Block[] _blocks = new Block[8];
    private int _loops;
    private readonly List<LoopHeader> _turning = [];
    private Label _enterLoop;
    private Label[] _table = [];
    private Label _tableDefault;

    private IlCompiler(ModuleData module, int functionIndex, FunctionCode code, int loop, int maxIl, int stackBytes)
    {
        _stackBytes = stackBytes;
        _module = module;
        _functionIndex = functionIndex;
        _code = code;
        _loop = loop;
        _maxIl = maxIl;
        _hasMemory = module.Memories.Length != 0;
        _raises = module.Tags.Length != 0;
        _types = new WasmValueType[code.FrameSlots + 1];
        _pending = new Pending[_types.Length];
        _pendingValue = new ulong[_types.Length];
        _signature = Signature(module, functionIndex);
        _delegateType = loop < 0 ? DirectType(_signature) : null;

        // A direct method takes the arguments of the function after the frame and returns its result, if it has
        // one and no more. Its first parameter only makes the delegate a closed one, which is the fast kind.
        Type[] parameters = [typeof(WasmStore), typeof(WasmInstance), typeof(int)];
        Type result = typeof(void);
        if (_delegateType is not null)
        {
            _first = 1;
            parameters = [typeof(object), .. parameters, .. _signature.Parameters.Select(ClrType)];
            if (_signature.Results.Length == 1)
            {
                result = ClrType(_signature.Results[0]);
            }
        }

        _result = result;
        _method = new DynamicMethod("wasm", result, parameters, typeof(WasmStore), skipVisibility: false);
        _il = new Emitter(_method);

        // A call without a store does nothing: it makes the .NET compiler finish before anything waits on it.
        Label run = _il.DefineLabel();
        LoadStore();
        _il.Emit(OpCodes.Brtrue, run);
        ReturnNothing();
        _il.MarkLabel(run);
        _memory = _hasMemory ? _il.DeclareLocal(typeof(byte[])) : null;
    }

    private void LoadStore() => LoadArgument(_first);

    private void LoadInstance() => LoadArgument(_first + 1);

    private void LoadFrame() => LoadArgument(_first + 2);

    private void LoadArgument(int index) => _il.Emit(OpCodes.Ldarg, (short)index);

    // Returns with a zero, where the method returns a value and nothing will look at it.
    private void ReturnNothing()
    {
        if (_result != typeof(void))
        {
            _zero ??= _il.DeclareLocal(_result);
            _il.Emit(OpCodes.Ldloc, _zero);
        }

        _il.Emit(OpCodes.Ret);
    }

    private static WasmFunctionType Signature(ModuleData module, int functionIndex) =>
        module.Types[module.FunctionTypes[functionIndex]].Function!;

    // The delegate type of a direct method for functions of this type; null when there is none, because there are
    // too many parameters for one or a type that compiled code does not hold.
    [UnconditionalSuppressMessage("Trimming", "IL2055", Justification = "Func and Action ask nothing of their type arguments.")]
    private static Type? DirectType(WasmFunctionType type)
    {
        if (type.Parameters.Length > MaxDirectParameters || !type.Parameters.All(Supports) || !type.Results.All(Supports))
        {
            return null;
        }

        Type[] arguments = [typeof(WasmStore), typeof(WasmInstance), typeof(int), .. type.Parameters.Select(ClrType)];
        return type.Results.Length == 1
            ? Functions[type.Parameters.Length].MakeGenericType([.. arguments, ClrType(type.Results[0])])
            : Actions[type.Parameters.Length].MakeGenericType(arguments);
    }

    /// <summary>
    /// Compiles a function, to be entered at its start (<paramref name="loop"/> -1) or at the header of that loop.
    /// Null when the function stays interpreted: it is too large, or it uses an instruction or a type of value
    /// that this compiler does not support yet.
    /// </summary>
    public static CompiledBody? Compile(ModuleData module, int functionIndex, FunctionCode code, int loop)
    {
        // Compiled accesses check against the array's length, which is not the size of a shared memory.
        if (module.SharesMemory)
        {
            return null;
        }

        int length = module.Bodies[functionIndex - module.ImportedFunctionCount].Length;
        // The compiled code knows one memory, and 32-bit addresses.
        if (length > MaxBodyBytes || code.FrameSlots > MaxFrameSlots || module.HasSeveralOrWideAddresses)
        {
            return null;
        }

        int maxIl = CompiledBody.MaxIl(length, code.FrameSlots);
        IlCompiler? compiler = Emit(module, functionIndex, code, loop, maxIl, 0);

        // A direct method carries what its frame may come to as a constant, so as to keep no register for it. That
        // is known once it has been emitted, so it is emitted again with it: the same IL but for the constant.
        if (compiler?._delegateType is not null && compiler._il.FrameBound <= MaxFrameBytes)
        {
            compiler = Emit(module, functionIndex, code, loop, maxIl, compiler.StackBytes);
        }

        return compiler?.Finish();
    }

    private static IlCompiler? Emit(
        ModuleData module, int functionIndex, FunctionCode code, int loop, int maxIl, int stackBytes)
    {
        var compiler = new IlCompiler(module, functionIndex, code, loop, maxIl, stackBytes);
        var sink = new ChargePoints<Sink>(new Sink(compiler));
        try
        {
            BodyDecoder.Decode(module, functionIndex, ref sink);
            compiler.ReturnNothing();

            // Checked as the body is: many clauses of many values each are far more IL than they are body.
            compiler.EmitSearches();
        }
        catch (LeftInterpretedException)
        {
            return null;
        }

        compiler.EmitExit();
        compiler.EmitDueBlocks();
        return compiler;
    }

    private CompiledBody? Finish()
    {
        if (_il.ILOffset > _maxIl || _il.FrameBound > MaxFrameBytes)
        {
            return null;
        }

        // Where Vector128 is done in software, its methods leave temporaries far past what either figure of a frame
        // allows for, so such functions stay interpreted.
        if (_il.UsesVectors && !Vector128.IsHardwareAccelerated)
        {
            return null;
        }

        // The method's own, before the entry's locals and calls are counted with it.
        int stackBytes = StackBytes;
        long figure = _il.SimpleFigure;
        long bound = _il.FrameBound;
        if (_delegateType is null)
        {
            var alone = _method.CreateDelegate<CompiledMethod>();
            alone(null!, null!, 0);
            return new CompiledBody(alone, null, CompiledBody.Cost(_il.ILOffset), stackBytes, figure, bound);
        }

        // The interpreter and the host enter through a method that takes the arguments from the frame.
        DynamicMethod entry = Entry(out int entryBytes);
        if (_il.ILOffset + entryBytes > _maxIl)
        {
            return null;
        }

        Delegate direct = _method.CreateDelegate(_delegateType, Closure);
        object?[] nothing = new object?[_signature.Parameters.Length + 3];
        direct.DynamicInvoke(nothing);
        var method = entry.CreateDelegate<CompiledMethod>(Closure);
        method(null!, null!, 0);
        return new CompiledBody(method, direct, CompiledBody.Cost(_il.ILOffset + entryBytes), stackBytes, figure, bound);
    }

    private void EmitCall(MethodInfo method) => _il.Emit(OpCodes.Call, method);

    [UnconditionalSuppressMessage("Trimming", "IL2070", Justification = "A delegate type keeps its Invoke method.")]
    private void EmitInvoke(Type delegateType) => _il.Emit(OpCodes.Callvirt, delegateType.GetMethod("Invoke")!);

    // Where a call keeps the delegate it has looked up: one local for each delegate type, however many calls.
    private LocalBuilder Callee(Type delegateType)
    {
        if (!_callees.TryGetValue(delegateType, out LocalBuilder? local))
        {
            _callees.Add(delegateType, local = _il.DeclareLocal(delegateType));
        }

        return local;
    }

    // What the method tells the store its frame takes. A small function says its simple figure, which the store
    // relies on. Any other says more than SmallFrame, which makes it look on every call, and twice its bound is
    // what the store's budgets count it as.
    private int StackBytes => _il.SimpleFigure <= CompiledBody.SmallFrame
        ? (int)_il.SimpleFigure
        : (int)Math.Max(2 * _il.FrameBound, CompiledBody.SmallFrame + 1);

    private void CheckSize()
    {
        if (_il.ILOffset > _maxIl || _il.FrameBound > MaxFrameBytes)
        {
            throw new LeftInterpretedException();
        }
    }

    // The CompiledMethod of a function with a direct method.
    private DynamicMethod Entry(out int bytes)
    {
        var entry = new DynamicMethod(
            "wasm-entry", typeof(void), [typeof(object), typeof(WasmStore), typeof(WasmInstance), typeof(int)],
            typeof(WasmStore), skipVisibility: false);
        Emitter method = _il;
        _il = new Emitter(entry);
        _first = 1;
        Label run = _il.DefineLabel();
        LoadStore();
        _il.Emit(OpCodes.Brtrue, run);
        _il.Emit(OpCodes.Ret);
        _il.MarkLabel(run);

        // Whoever calls here has entered the function, as the interpreter does; the direct method does that
        // itself, so it is undone first.
        LoadStore();
        _il.Emit(OpCodes.Ldc_I8, Units);
        CallStore("UndoEnter");
        _il.Emit(OpCodes.Ldnull);
        LoadStore();
        LoadInstance();
        LoadFrame();
        for (int i = 0; i < _signature.Parameters.Length; i++)
        {
            ReadSlot(_localSlots[i], _signature.Parameters[i]);
        }

        EmitCall(_method);
        if (_signature.Results.Length == 1)
        {
            LocalBuilder result = _il.DeclareLocal(_result);
            _il.Emit(OpCodes.Stloc, result);

            // Nothing is returned when something was raised, and the slot may hold what goes with it.
            Label raised = _il.DefineLabel();
            if (_raises)
            {
                LoadStore();
                _il.Emit(OpCodes.Ldfld, Raised);
                _il.Emit(OpCodes.Brtrue, raised);
            }

            WriteSlot(0, _signature.Results[0], result);
            _il.MarkLabel(raised);
        }

        LoadStore();
        CallStore("RedoEnter");
        _il.Emit(OpCodes.Ret);
        bytes = _il.ILOffset;
        _il = method;
        return entry;
    }

    // What entering the function costs: a unit, and one for so many locals that are not parameters.
    private long Units => _code.CallUnits;

    private static Dictionary<Opcode, (MethodInfo, WasmValueType[], WasmValueType)> MakeCalls()
    {
        var calls = new Dictionary<Opcode, (MethodInfo, WasmValueType[], WasmValueType)>();
        foreach (MethodInfo method in typeof(Operations).GetMethods(BindingFlags.Static | BindingFlags.Public))
        {
            if (Enum.TryParse(method.Name, out Opcode opcode))
            {
                ParameterInfo[] parameters = method.GetParameters();
                // Loads and stores take the memory and the offset besides their operands.
                bool memory = parameters[0].ParameterType == typeof(byte[]);
                WasmValueType[] operands = memory
                    ? [WasmValueType.I32, .. parameters.Skip(3).Select(p => TypeOf(p.ParameterType))]
                    : [.. parameters.Select(p => TypeOf(p.ParameterType))];
                calls.Add(opcode, (method, operands, method.ReturnType == typeof(void) ? default : TypeOf(method.ReturnType)));
            }
        }

        return calls;
    }

    private static WasmValueType TypeOf(Type type) =>
        type == typeof(int) ? WasmValueType.I32
        : type == typeof(long) ? WasmValueType.I64
        : type == typeof(float) ? WasmValueType.F32
        : WasmValueType.F64;

    private static Type ClrType(WasmValueType type) =>
        type == WasmValueType.I32 ? typeof(int)
        : type == WasmValueType.I64 ? typeof(long)
        : type == WasmValueType.F32 ? typeof(float)
        : type == WasmValueType.F64 ? typeof(double)
        : type == WasmValueType.V128 ? typeof(Vector128<byte>)
        : type.IsReference ? typeof(object)
        : throw new LeftInterpretedException();

    // What has a compiled form so far. Everything a function holds or passes on is checked before any IL for it
    // is emitted, so that a type or instruction added to the engine stays interpreted until it is added here.
    private static bool Supports(WasmValueType type) =>
        type == WasmValueType.I32 || type == WasmValueType.I64 || type == WasmValueType.F32
        || type == WasmValueType.F64 || type == WasmValueType.V128 || type == WasmValueType.FuncRef || type == WasmValueType.ExternRef
        || type == WasmValueType.ExnRef || type == WasmValueType.ExnRef.AsNonNull();

    private static void Require(ReadOnlySpan<WasmValueType> types)
    {
        foreach (WasmValueType type in types)
        {
            if (!Supports(type))
            {
                throw new LeftInterpretedException();
            }
        }
    }

    private static MethodInfo Method(
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicMethods | DynamicallyAccessedMemberTypes.NonPublicMethods)]
        Type type,
        string name) => type.GetMethod(name, Members | BindingFlags.Static) ?? throw new MissingMethodException(type.Name, name);

    private static MethodInfo Helper(string name) => Method(typeof(Operations), name);

    private void CallStore(string name) => EmitCall(Method(typeof(WasmStore), name));

    private LocalBuilder Operand(int slot, WasmValueType type)
    {
        // By the .NET type: a reference may be read as a supertype of what it was written as.
        Type held = ClrType(type);
        if (!_operands.TryGetValue((slot, held), out LocalBuilder? local))
        {
            _operands.Add((slot, held), local = _il.DeclareLocal(held));
        }

        return local;
    }

    // Puts an operand on the IL stack. One that is already there is taken as it is, so it has to be the first
    // operand its instruction loads (see FirstOperand).
    private void Load(int slot, WasmValueType type)
    {
        if (slot == _onStack)
        {
            _onStack = -1;
            return;
        }

        switch (_pending[slot])
        {
            case Pending.Local:
                _il.Emit(OpCodes.Ldloc, _locals[(int)_pendingValue[slot]]);
                break;
            case Pending.Constant:
                LoadConstant(type, _pendingValue[slot]);
                break;
            default:
                _il.Emit(OpCodes.Ldloc, Operand(slot, type));
                break;
        }
    }

    // Pops the IL stack into an operand slot.
    private void Push(int slot, WasmValueType type)
    {
        Discard(slot);
        _types[slot] = type;
        _il.Emit(OpCodes.Stloc, Operand(slot, type));
    }

    // Leaves a result on the IL stack, for the next instruction to take from there. Only for an instruction that
    // emits nothing after it: no branch may be taken, and nothing may look for the value in its local.
    private void Leave(int slot, WasmValueType type)
    {
        Discard(slot);
        _types[slot] = type;
        _onStack = slot;
    }

    // Notes an operand that needs no IL until something wants it.
    private void Defer(int slot, WasmValueType type, Pending kind, ulong value)
    {
        Discard(slot);
        _types[slot] = type;
        _pending[slot] = kind;
        _pendingValue[slot] = value;
        _lazy.Add(slot);
    }

    // Forgets the operands from this slot up, which have been consumed.
    private void Discard(int from)
    {
        if (_onStack >= from)
        {
            _il.Emit(OpCodes.Pop);
            _onStack = -1;
        }

        while (_lazy.Count != 0 && _lazy[^1] >= from)
        {
            _pending[_lazy[^1]] = Pending.None;
            _lazy.RemoveAt(_lazy.Count - 1);
        }
    }

    private void Spill()
    {
        if (_onStack >= 0)
        {
            _il.Emit(OpCodes.Stloc, Operand(_onStack, _types[_onStack]));
            _onStack = -1;
        }
    }

    // Writes a deferred operand to its local. What is on the IL stack stays where it is.
    private void Materialize(int slot)
    {
        Load(slot, _types[slot]);
        _il.Emit(OpCodes.Stloc, Operand(slot, _types[slot]));
        _pending[slot] = Pending.None;
    }

    // Every operand to its local, and the IL stack empty. This is what all control flow, calls and every
    // instruction not listed in Instruction find, so that only straight runs of simple instructions differ.
    private void Flush()
    {
        Spill();
        foreach (int slot in _lazy)
        {
            Materialize(slot);
        }

        _lazy.Clear();
    }

    // Before a local changes: operands that stand for its old value take it now.
    private void SaveAliases(int local)
    {
        for (int i = _lazy.Count - 1; i >= 0; i--)
        {
            int slot = _lazy[i];
            if (_pending[slot] == Pending.Local && _pendingValue[slot] == (ulong)local)
            {
                Materialize(slot);
                _lazy.RemoveAt(i);
            }
        }
    }

    private void Int(int value) => _il.Emit(OpCodes.Ldc_I4, value);

    private static readonly FieldInfo Stack = typeof(WasmStore).GetField("_stack", Members)!;
    private static readonly FieldInfo References = typeof(WasmStore).GetField("_references", Members)!;

    // The address of a frame slot's element in one of the store's arrays: array, then index.
    private void SlotAddress(FieldInfo array, int slot)
    {
        LoadStore();
        _il.Emit(OpCodes.Ldfld, array);
        LoadFrame();
        Int(slot);
        _il.Emit(OpCodes.Add);
    }

    private void ReadSlot(int slot, WasmValueType type)
    {
        if (type.IsReference)
        {
            SlotAddress(References, slot);
            _il.Emit(OpCodes.Ldelem_Ref);
            return;
        }

        if (type == WasmValueType.V128)
        {
            ReadVectorSlot(slot);
            return;
        }

        SlotAddress(Stack, slot);
        _il.Emit(OpCodes.Ldelem_I8);
        if (type == WasmValueType.I32)
        {
            _il.Emit(OpCodes.Conv_I4);
        }
        else if (type == WasmValueType.F32)
        {
            _il.Emit(OpCodes.Conv_I4);
            EmitCall(Helper(nameof(Operations.F32ReinterpretI32)));
        }
        else if (type == WasmValueType.F64)
        {
            EmitCall(Helper(nameof(Operations.F64ReinterpretI64)));
        }
    }

    private void WriteSlot(int slot, WasmValueType type, LocalBuilder value)
    {
        if (type.IsReference)
        {
            SlotAddress(References, slot);
            _il.Emit(OpCodes.Ldloc, value);
            _il.Emit(OpCodes.Stelem_Ref);
            return;
        }

        if (type == WasmValueType.V128)
        {
            WriteVectorSlot(slot, value);
            return;
        }

        SlotAddress(Stack, slot);
        _il.Emit(OpCodes.Ldloc, value);
        if (type == WasmValueType.F32)
        {
            EmitCall(Helper(nameof(Operations.I32ReinterpretF32)));
            _il.Emit(OpCodes.Conv_U8);
        }
        else if (type == WasmValueType.F64)
        {
            EmitCall(Helper(nameof(Operations.I64ReinterpretF64)));
        }
        else if (type == WasmValueType.I32)
        {
            _il.Emit(OpCodes.Conv_U8);
        }

        _il.Emit(OpCodes.Stelem_I8);
    }

    // The memory may be a new array after anything that can grow it or run host code.
    private void ReloadMemory()
    {
        if (_memory is not null)
        {
            // The module has a memory, so the instance has one, and two loads reach its array: no call, and no
            // temporary in the frame, after every call a function makes.
            LoadInstance();
            _il.Emit(OpCodes.Ldfld, typeof(WasmInstance).GetField(nameof(WasmInstance.Memory), Members)!);
            _il.Emit(OpCodes.Ldfld, typeof(WasmMemory).GetField(nameof(WasmMemory.Bytes), Members)!);
            _il.Emit(OpCodes.Stloc, _memory);
        }
    }

    // Counts a loop turn and goes back to the header, by way of the loop's own block out of line when the turn
    // makes work of the store's due.
    private void Turn(LoopHeader loop)
    {
        LoadStore();
        CallStore("TurnDue");
        _il.Emit(OpCodes.Brtrue, loop.Due);
        _il.Emit(OpCodes.Br, loop.Header);
        if (!loop.Turns)
        {
            loop.Turns = true;
            _turning.Add(loop);
        }
    }

    // What a loop does when work comes due, after the body. It is a call, and a value that lives across a call
    // is one the .NET compiler keeps in memory for the whole loop, however rare the call. So every value the
    // header holds goes to its frame slot before it and comes back after it, and none lives across. Each value
    // moved adds to the frame and to the IL, so a function moves a limited number, and only while both its
    // limits keep room for the blocks still to come; a loop left out keeps its values where they are.
    private void EmitDueBlocks()
    {
        int left = MaxMovedPerFunction;
        for (int index = 0; index < _turning.Count; index++)
        {
            LoopHeader loop = _turning[index];

            // A vector counts as two values: it takes about twice the IL to move, and more calls.
            int values = _locals.Length + loop.Operands.Length
                + _localTypes.Count(t => t == WasmValueType.V128) + loop.Operands.Count(o => o.Type == WasmValueType.V128);
            int after = _turning.Count - index - 1;
            bool move = values <= MaxMovedPerLoop && values <= left
                && _il.ILOffset + (values * MovedBytes) + ((after + 1) * DueBytes) + EntryBytes <= _maxIl
                && _il.FrameBound + ((long)values * MovedFrameBytes) + ((after + 1L) * DueFrameBytes) <= MaxFrameBytes;
            left -= move ? values : 0;
            _il.MarkLabel(loop.Due);
            if (move)
            {
                for (int i = 0; i < _locals.Length; i++)
                {
                    WriteSlot(_localSlots[i], _localTypes[i], _locals[i]);
                }

                foreach ((int slot, WasmValueType type) in loop.Operands)
                {
                    WriteSlot(slot, type, Operand(slot, type));
                }
            }

            LoadStore();
            CallStore("Refill");
            if (move)
            {
                for (int i = 0; i < _locals.Length; i++)
                {
                    ReadSlot(_localSlots[i], _localTypes[i]);
                    _il.Emit(OpCodes.Stloc, _locals[i]);
                }

                foreach ((int slot, WasmValueType type) in loop.Operands)
                {
                    ReadSlot(slot, type);
                    _il.Emit(OpCodes.Stloc, Operand(slot, type));
                }
            }

            ReloadMemory();
            _il.Emit(OpCodes.Br, loop.Header);
        }
    }

    // Not inlined as a loop turn's count is: a long function has many of these, and they would grow its frame.
    private void Charge()
    {
        // A value left on the IL stack across a call would get a temporary of the .NET compiler's own, in a frame
        // whose figures count only what is emitted.
        Spill();
        LoadStore();
        CallStore("ChargeStretch");
    }

    private void Begin(in BodyInfo body)
    {
        Require(body.Locals);
        Require(body.Type.Results.AsSpan());
        _operandBase = body.OperandBase;
        _locals = new LocalBuilder[body.Locals.Length];
        _localTypes = body.Locals.ToArray();
        _localSlots = body.LocalSlots.ToArray();
        for (int i = 0; i < _locals.Length; i++)
        {
            _locals[i] = _il.DeclareLocal(ClrType(_localTypes[i]));
        }

        _region = NewRegion(null);
        _blocks[0] = new Block { Inside = _region };

        // At the start only the parameters have values; at a loop header every local does.
        int count = _loop < 0 ? body.Type.Parameters.Length : _locals.Length;
        for (int i = 0; i < count; i++)
        {
            if (_delegateType is not null)
            {
                LoadArgument(_first + 3 + i);
            }
            else
            {
                ReadSlot(_localSlots[i], _localTypes[i]);
            }

            _il.Emit(OpCodes.Stloc, _locals[i]);
        }

        if (_delegateType is not null)
        {
            EnterDirect();
        }

        ReloadMemory();

        if (_loop >= 0)
        {
            _enterLoop = _il.DefineLabel();
            _il.Emit(OpCodes.Br, _enterLoop);
        }
    }

    // What the interpreter's Enter does, in a direct method. When the host stack is running low the function
    // is interpreted instead: the arguments go to the frame, where the interpreter expects them.
    private void EnterDirect()
    {
        Label body = _il.DefineLabel();
        LoadStore();
        LoadFrame();
        Int(_code.FrameSlots);
        _il.Emit(OpCodes.Add);
        _il.Emit(OpCodes.Ldc_I8, Units);
        Int(_stackBytes);
        CallStore("EnterDirect");
        _il.Emit(OpCodes.Brtrue, body);
        for (int i = 0; i < _signature.Parameters.Length; i++)
        {
            WriteSlot(_localSlots[i], _signature.Parameters[i], _locals[i]);
        }

        LoadStore();
        LoadInstance();
        Int(_functionIndex);
        LoadFrame();
        CallStore("InterpretDirect");
        if (_signature.Results.Length == 1)
        {
            ReadSlot(0, _signature.Results[0]);
        }

        _il.Emit(OpCodes.Ret);
        _il.MarkLabel(body);
    }

    private void SetBlock(int depth, Block block)
    {
        if (depth >= _blocks.Length)
        {
            Array.Resize(ref _blocks, Math.Max(depth + 1, _blocks.Length * 2));
        }

        _blocks[depth] = block;
    }

    private void SetTypes(int slot, ReadOnlySpan<WasmValueType> types)
    {
        foreach (WasmValueType type in types)
        {
            _types[slot] = type;
            slot += FrameLayout.Width(type);
        }
    }

    private void BeginBlock(in BlockInfo info)
    {
        Require(info.Parameters);
        Require(info.Results);
        SetBlock(info.Depth, new Block { Label = _il.DefineLabel(), Inside = _region });
    }

    private void BeginLoop(in BlockInfo info)
    {
        Require(info.Parameters);
        Require(info.Results);
        var block = new Block { Label = _il.DefineLabel(), Inside = _region };
        var operands = new List<(int, WasmValueType)>();
        for (int slot = _operandBase; slot < info.BaseSlot; slot += FrameLayout.Width(_types[slot]))
        {
            operands.Add((slot, _types[slot]));
        }

        int parameterSlot = info.BaseSlot;
        foreach (WasmValueType type in info.Parameters)
        {
            operands.Add((parameterSlot, type));
            parameterSlot += FrameLayout.Width(type);
        }

        block.Loop = new LoopHeader(block.Label, _il.DefineLabel(), [.. operands]);
        SetBlock(info.Depth, block);
        if (_loops++ == _loop)
        {
            // The operands live here, below the loop's parameters and in them, are read from the frame by the
            // entry out of line.
            _il.Emit(OpCodes.Br, block.Label);
            _il.MarkLabel(_enterLoop);
            int end = info.BaseSlot + FrameLayout.Width(info.Parameters);
            for (int slot = _operandBase; slot < end; slot += FrameLayout.Width(_types[slot]))
            {
                ReadSlot(slot, _types[slot]);
                _il.Emit(OpCodes.Stloc, Operand(slot, _types[slot]));
            }
        }

        _il.MarkLabel(block.Label);
    }

    private void BeginIf(in BlockInfo info)
    {
        Require(info.Parameters);
        Require(info.Results);
        var block = new Block { Label = _il.DefineLabel(), Else = _il.DefineLabel(), Inside = _region };
        SetBlock(info.Depth, block);
        Condition(info.ConditionSlot);
        _il.Emit(OpCodes.Brfalse, block.Else);
    }

    private void BeginElse(in BlockInfo info)
    {
        ref Block block = ref _blocks[info.Depth];
        if (info.FallsThrough)
        {
            _il.Emit(OpCodes.Br, block.Label);
        }

        _il.MarkLabel(block.Else);
        block.HasElse = true;
        SetTypes(info.BaseSlot, info.Parameters);
    }

    private void EndBlock(in BlockInfo info)
    {
        if (info.Depth == 0)
        {
            if (info.FallsThrough)
            {
                Return(info.BaseSlot, info.Results);
            }

            return;
        }

        Block block = _blocks[info.Depth];
        if (info.Kind == LabelKind.If && !block.HasElse)
        {
            _il.MarkLabel(block.Else);
        }

        if (info.Kind != LabelKind.Loop)
        {
            _il.MarkLabel(block.Label);
        }

        // A try or try_table ends.
        if (block.Own is not null)
        {
            _region = block.Outer!;
        }

        SetTypes(info.BaseSlot, info.Results);
    }

    private void Return(int source, ReadOnlySpan<WasmValueType> types)
    {
        bool typed = _result != typeof(void);
        for (int i = 0, at = 0; i < types.Length && !typed; at += FrameLayout.Width(types[i++]))
        {
            WriteSlot(at, types[i], Operand(source + at, types[i]));
        }

        if (typed)
        {
            Load(source, types[0]);
        }

        if (_delegateType is null)
        {
            _il.Emit(OpCodes.Ret);
            return;
        }

        // A direct method leaves in one place, however many ways lead there.
        if (typed)
        {
            _returned ??= _il.DeclareLocal(_result);
            _il.Emit(OpCodes.Stloc, _returned);
        }

        _exit ??= _il.DefineLabel();
        _il.Emit(OpCodes.Br, _exit.Value);
    }

    private void EmitExit()
    {
        if (_exit is not { } exit)
        {
            return;
        }

        _il.MarkLabel(exit);
        LoadStore();
        Int(_stackBytes);
        CallStore("LeaveDirect");
        if (_returned is not null)
        {
            _il.Emit(OpCodes.Ldloc, _returned);
        }

        _il.Emit(OpCodes.Ret);
    }

    private static bool Moves(in BranchInfo branch) => branch.SourceSlot != branch.TargetSlot && branch.Values.Length != 0;

    private void Branch(in BranchInfo branch)
    {
        // A br_table has a branch for each target, and each may move hundreds of values.
        CheckSize();

        if (branch.Depth == 0)
        {
            Return(branch.SourceSlot, branch.Values);
            return;
        }

        if (Moves(branch))
        {
            // Upwards in order is safe: a value never moves to a higher slot.
            int at = 0;
            foreach (WasmValueType type in branch.Values)
            {
                Load(branch.SourceSlot + at, type);
                _il.Emit(OpCodes.Stloc, Operand(branch.TargetSlot + at, type));
                at += FrameLayout.Width(type);
            }
        }

        if (_blocks[branch.Depth].Loop is { } loop)
        {
            Turn(loop);
        }
        else
        {
            _il.Emit(OpCodes.Br, _blocks[branch.Depth].Label);
        }
    }

    // The i32 a branch or an if decides on, on the IL stack above operands that are all where the target looks.
    private void Condition(int slot)
    {
        // A result below the condition has to leave the IL stack before the condition goes on top of it.
        if (_onStack != slot)
        {
            Spill();
        }

        Load(slot, WasmValueType.I32);
        Discard(slot);
        Flush();
    }

    private void BranchIf(int conditionSlot, in BranchInfo branch)
    {
        Condition(conditionSlot);
        if (branch.Depth != 0 && branch.TargetKind != LabelKind.Loop && !Moves(branch))
        {
            _il.Emit(OpCodes.Brtrue, _blocks[branch.Depth].Label);
            return;
        }

        Label skip = _il.DefineLabel();
        _il.Emit(OpCodes.Brfalse, skip);
        Branch(branch);
        _il.MarkLabel(skip);
    }

    private void BranchTable(int selectorSlot, int targetCount)
    {
        _table = new Label[targetCount];
        for (int i = 0; i < targetCount; i++)
        {
            _table[i] = _il.DefineLabel();
        }

        _tableDefault = _il.DefineLabel();
        Condition(selectorSlot);
        _il.Emit(OpCodes.Switch, _table);
        _il.Emit(OpCodes.Br, _tableDefault);
    }

    private void BranchTableTarget(int index, in BranchInfo branch)
    {
        _il.MarkLabel(index < _table.Length ? _table[index] : _tableDefault);
        Branch(branch);
    }

    private void LoadConstant(WasmValueType type, ulong bits)
    {
        if (type == WasmValueType.I32)
        {
            Int((int)bits);
        }
        else if (type == WasmValueType.I64)
        {
            _il.Emit(OpCodes.Ldc_I8, (long)bits);
        }
        else if (type == WasmValueType.F32)
        {
            float value = BitConverter.UInt32BitsToSingle((uint)bits);
            if (float.IsNaN(value))
            {
                Int((int)bits);
                EmitCall(Helper(nameof(Operations.SingleFromBits)));
            }
            else
            {
                _il.Emit(OpCodes.Ldc_R4, value);
            }
        }
        else
        {
            double value = BitConverter.UInt64BitsToDouble(bits);
            if (double.IsNaN(value))
            {
                _il.Emit(OpCodes.Ldc_I8, (long)bits);
                EmitCall(Helper(nameof(Operations.DoubleFromBits)));
            }
            else
            {
                _il.Emit(OpCodes.Ldc_R8, value);
            }
        }
    }

    // A call goes straight to the callee's direct method when there is one: the function's own, or one the
    // instance has paid for. Otherwise it goes through the store, with the arguments in the frame.
    private void Call(WasmFunctionType type, int argumentSlot, in InstructionInfo instruction)
    {
        Require(type.Parameters.AsSpan());
        Require(type.Results.AsSpan());
        bool indirect = instruction.Opcode == Opcode.CallIndirect;
        bool single = type.Results.Length == 1;
        Type? delegateType = DirectType(type);
        Label done = _il.DefineLabel();
        Label slow = _il.DefineLabel();
        if (delegateType is not null)
        {
            bool self = !indirect && instruction.Index == _functionIndex && _delegateType is not null;
            if (self)
            {
                _il.Emit(OpCodes.Ldnull);
            }
            else if (indirect || instruction.Index >= _module.ImportedFunctionCount)
            {
                LocalBuilder callee = Callee(delegateType);
                if (indirect)
                {
                    LoadInstance();
                    Int(instruction.Index2);
                    Load(instruction.Top - 1, WasmValueType.I32);
                    Int(instruction.Index);
                    CallStore("FindDirect");
                }
                else
                {
                    LoadInstance();
                    _il.Emit(OpCodes.Ldfld, typeof(WasmInstance).GetField(nameof(WasmInstance.Direct), Members)!);
                    Int(instruction.Index - _module.ImportedFunctionCount);
                    _il.Emit(OpCodes.Ldelem_Ref);
                }

                _il.Emit(OpCodes.Isinst, delegateType);
                _il.Emit(OpCodes.Stloc, callee);
                _il.Emit(OpCodes.Ldloc, callee);
                _il.Emit(OpCodes.Brfalse, slow);
                _il.Emit(OpCodes.Ldloc, callee);
            }
            else
            {
                delegateType = null;
            }

            if (delegateType is not null)
            {
                LoadStore();
                LoadInstance();
                LoadFrame();
                Int(argumentSlot);
                _il.Emit(OpCodes.Add);
                int argument = argumentSlot;
                foreach (WasmValueType parameter in type.Parameters)
                {
                    Load(argument, parameter);
                    argument += FrameLayout.Width(parameter);
                }

                if (self)
                {
                    EmitCall(_method);
                }
                else
                {
                    EmitInvoke(delegateType);
                }

                if (single)
                {
                    Push(argumentSlot, type.Results[0]);
                }

                _il.Emit(OpCodes.Br, done);
            }
        }

        _il.MarkLabel(slow);
        for (int i = 0, at = argumentSlot; i < type.Parameters.Length; at += FrameLayout.Width(type.Parameters[i++]))
        {
            WriteSlot(at, type.Parameters[i], Operand(at, type.Parameters[i]));
        }

        LoadStore();
        LoadInstance();
        if (indirect)
        {
            Int(instruction.Index2);
            Load(instruction.Top - 1, WasmValueType.I32);
        }

        Int(instruction.Index);
        LoadFrame();
        Int(argumentSlot);
        _il.Emit(OpCodes.Add);
        CallStore(indirect ? "CallTable" : "CallDirect");
        if (single)
        {
            ReadSlot(argumentSlot, type.Results[0]);
            Push(argumentSlot, type.Results[0]);
        }

        _il.MarkLabel(done);
        ReloadMemory();
        CheckRaised();

        // A direct method with several results leaves them in its frame, as the others do.
        if (!single)
        {
            for (int i = 0, at = argumentSlot; i < type.Results.Length; at += FrameLayout.Width(type.Results[i++]))
            {
                ReadSlot(at, type.Results[i]);
                Push(at, type.Results[i]);
            }
        }
    }

    // Table and bulk memory instructions run the interpreter's own code on the frame's slots, where their
    // operands are written first.
    private void Bulk(Op op, int slot, ReadOnlySpan<WasmValueType> operands, WasmValueType result, int index, int index2)
    {
        for (int i = 0; i < operands.Length; i++)
        {
            WriteSlot(slot + i, operands[i], Operand(slot + i, operands[i]));
        }

        LoadStore();
        LoadInstance();
        Int((int)op);
        Int(slot);
        Int(index);
        Int(index2);
        LoadFrame();
        CallStore("BulkCompiled");
        if (result != default)
        {
            ReadSlot(slot, result);
            Push(slot, result);
        }
    }

    private static readonly FieldInfo Low = typeof(WasmGlobal).GetField(nameof(WasmGlobal.Low), Members)!;
    private static readonly FieldInfo High = typeof(WasmGlobal).GetField(nameof(WasmGlobal.High), Members)!;
    private static readonly FieldInfo Reference = typeof(WasmGlobal).GetField(nameof(WasmGlobal.Reference), Members)!;

    private void Global(int index)
    {
        LoadInstance();
        _il.Emit(OpCodes.Ldfld, typeof(WasmInstance).GetField(nameof(WasmInstance.Globals), Members)!);
        Int(index);
        _il.Emit(OpCodes.Ldelem_Ref);
    }

    private void GlobalGet(int slot, WasmValueType type, int index)
    {
        if (type == WasmValueType.V128)
        {
            VectorGlobalGet(slot, index);
            return;
        }

        Global(index);
        _il.Emit(OpCodes.Ldfld, type.IsReference ? Reference : Low);
        if (type == WasmValueType.I32)
        {
            _il.Emit(OpCodes.Conv_I4);
        }
        else if (type == WasmValueType.F32)
        {
            _il.Emit(OpCodes.Conv_I4);
            EmitCall(Helper(nameof(Operations.F32ReinterpretI32)));
        }
        else if (type == WasmValueType.F64)
        {
            EmitCall(Helper(nameof(Operations.F64ReinterpretI64)));
        }

        Leave(slot, type);
    }

    private void GlobalSet(int slot, WasmValueType type, int index)
    {
        if (type == WasmValueType.V128)
        {
            VectorGlobalSet(slot, index);
            return;
        }

        Global(index);
        Load(slot, type);
        if (type == WasmValueType.F32)
        {
            EmitCall(Helper(nameof(Operations.I32ReinterpretF32)));
            _il.Emit(OpCodes.Conv_U8);
        }
        else if (type == WasmValueType.F64)
        {
            EmitCall(Helper(nameof(Operations.I64ReinterpretF64)));
        }
        else if (type == WasmValueType.I32)
        {
            _il.Emit(OpCodes.Conv_U8);
        }

        _il.Emit(OpCodes.Stfld, type.IsReference ? Reference : Low);
    }

    // Integer instructions that are one or a few IL instructions; false for any other opcode.
    private bool Simple(Opcode opcode, int top)
    {
        WasmValueType operand = opcode is (>= Opcode.I64Eqz and <= Opcode.I64GeU) or (>= Opcode.I64Add and <= Opcode.I64ShrU)
            or Opcode.I32WrapI64
            ? WasmValueType.I64
            : opcode is >= Opcode.F32Eq and <= Opcode.F32Ge ? WasmValueType.F32
            : opcode is >= Opcode.F64Eq and <= Opcode.F64Ge ? WasmValueType.F64
            : WasmValueType.I32;
        WasmValueType result = WasmValueType.I32;
        switch (opcode)
        {
            case Opcode.I32Eqz:
                Load(top - 1, operand);
                Int(0);
                _il.Emit(OpCodes.Ceq);
                Leave(top - 1, result);
                return true;
            case Opcode.I64Eqz:
                Load(top - 1, operand);
                _il.Emit(OpCodes.Ldc_I8, 0L);
                _il.Emit(OpCodes.Ceq);
                Leave(top - 1, result);
                return true;
            case Opcode.I32WrapI64:
                Load(top - 1, operand);
                _il.Emit(OpCodes.Conv_I4);
                Leave(top - 1, result);
                return true;
            case Opcode.I64ExtendI32S:
            case Opcode.I64ExtendI32U:
                Load(top - 1, operand);
                _il.Emit(opcode == Opcode.I64ExtendI32S ? OpCodes.Conv_I8 : OpCodes.Conv_U8);
                Leave(top - 1, WasmValueType.I64);
                return true;
        }

        (OpCode Il, bool Negate) comparison = opcode switch
        {
            Opcode.I32Eq or Opcode.I64Eq or Opcode.F32Eq or Opcode.F64Eq => (OpCodes.Ceq, false),
            Opcode.I32Ne or Opcode.I64Ne or Opcode.F32Ne or Opcode.F64Ne => (OpCodes.Ceq, true),
            Opcode.I32LtS or Opcode.I64LtS or Opcode.F32Lt or Opcode.F64Lt => (OpCodes.Clt, false),
            Opcode.I32LtU or Opcode.I64LtU => (OpCodes.Clt_Un, false),
            Opcode.I32GtS or Opcode.I64GtS or Opcode.F32Gt or Opcode.F64Gt => (OpCodes.Cgt, false),
            Opcode.I32GtU or Opcode.I64GtU => (OpCodes.Cgt_Un, false),
            Opcode.I32LeS or Opcode.I64LeS => (OpCodes.Cgt, true),
            Opcode.I32GeS or Opcode.I64GeS => (OpCodes.Clt, true),

            // The "unordered" forms make the negation false for a NaN, as the float comparisons require.
            Opcode.I32LeU or Opcode.I64LeU or Opcode.F32Le or Opcode.F64Le => (OpCodes.Cgt_Un, true),
            Opcode.I32GeU or Opcode.I64GeU or Opcode.F32Ge or Opcode.F64Ge => (OpCodes.Clt_Un, true),
            _ => default,
        };
        if (comparison.Il != default)
        {
            Load(top - 2, operand);
            Load(top - 1, operand);
            _il.Emit(comparison.Il);
            if (comparison.Negate)
            {
                Int(0);
                _il.Emit(OpCodes.Ceq);
            }

            Leave(top - 2, result);
            return true;
        }

        OpCode arithmetic = opcode switch
        {
            Opcode.I32Add or Opcode.I64Add => OpCodes.Add,
            Opcode.I32Sub or Opcode.I64Sub => OpCodes.Sub,
            Opcode.I32Mul or Opcode.I64Mul => OpCodes.Mul,
            Opcode.I32And or Opcode.I64And => OpCodes.And,
            Opcode.I32Or or Opcode.I64Or => OpCodes.Or,
            Opcode.I32Xor or Opcode.I64Xor => OpCodes.Xor,
            Opcode.I32Shl or Opcode.I64Shl => OpCodes.Shl,
            Opcode.I32ShrS or Opcode.I64ShrS => OpCodes.Shr,
            _ => default,
        };
        if (opcode is Opcode.I32ShrU or Opcode.I64ShrU)
        {
            ShiftRightUnsigned(opcode == Opcode.I64ShrU, top);
            return true;
        }

        if (arithmetic == default)
        {
            return false;
        }

        Load(top - 2, operand);
        Load(top - 1, operand);

        if (arithmetic == OpCodes.Shl || arithmetic == OpCodes.Shr)
        {
            MaskCount(operand == WasmValueType.I64);
        }

        _il.Emit(arithmetic);
        Leave(top - 2, operand);
        return true;
    }

    // IL leaves a shift by the width or more undefined; WebAssembly takes the count modulo the width.
    private void MaskCount(bool wide)
    {
        if (wide)
        {
            _il.Emit(OpCodes.Conv_I4);
        }

        Int(wide ? 63 : 31);
        _il.Emit(OpCodes.And);
    }

    // The .NET compiler reads (x << n) | (x >>> (width - n)), or the same with ^, as a rotation, and .NET 10 on
    // x64 then tests the result for zero with flags that a rotation does not set, so a branch on it goes the
    // wrong way. No unsigned shift of the operand's own width is emitted, which leaves it nothing to read so:
    // an i32 is shifted as 64 bits, and an i64 is shifted with its sign and then masked.
    private void ShiftRightUnsigned(bool wide, int top)
    {
        WasmValueType type = wide ? WasmValueType.I64 : WasmValueType.I32;
        Load(top - 2, type);
        if (!wide)
        {
            _il.Emit(OpCodes.Conv_U8);
        }

        Load(top - 1, type);
        MaskCount(wide);
        if (wide)
        {
            _il.Emit(OpCodes.Shr);
            _il.Emit(OpCodes.Ldc_I8, -1L);
            Load(top - 1, type);
            MaskCount(wide);
            _il.Emit(OpCodes.Shr_Un);
            _il.Emit(OpCodes.And);
        }
        else
        {
            _il.Emit(OpCodes.Shr_Un);
            _il.Emit(OpCodes.Conv_I4);
        }

        Leave(top - 2, type);
    }

    private void Instruction(in InstructionInfo instruction)
    {
        CheckSize();

        Opcode opcode = instruction.Opcode;
        int top = instruction.Top;
        int index = instruction.Index;
        WasmValueType type = instruction.ValueType;
        WasmValueType i32 = WasmValueType.I32;
        // ref.func gives the function's own type, which compiled code holds as a funcref: whatever would need the
        // exact type does not have a compiled form, and finds that out by itself.
        if (type != default && opcode != Opcode.RefFunc && !Supports(type))
        {
            throw new LeftInterpretedException();
        }

        Discard(top);
        if (!Defers(opcode))
        {
            Flush();
        }
        else if (opcode is not (Opcode.Nop or Opcode.Drop or Opcode.LocalGet or Opcode.I32Const or Opcode.I64Const
            or Opcode.F32Const or Opcode.F64Const) && _onStack != FirstOperand(opcode, top))
        {
            Spill();
        }

        switch (opcode)
        {
            case Opcode.Nop:
                break;
            case Opcode.Drop:
                Discard(top - 1);
                break;
            case Opcode.Unreachable:
                Int((int)WasmTrapKind.Unreachable);
                EmitCall(Method(typeof(Traps), nameof(Traps.Throw)));
                ReturnNothing();
                break;

            case Opcode.Throw:
                Throw(index, (int)instruction.Value);
                break;
            case Opcode.ThrowRef:
                ThrowReference(Operand(top - 1, _types[top - 1]));
                break;
            case Opcode.Rethrow:
                Rethrow(index);
                break;

            case Opcode.Call:
                Call(_module.Types[_module.FunctionTypes[index]].Function!, (int)instruction.Value, instruction);
                break;
            case Opcode.CallIndirect:
                Call(_module.Types[index].Function!, (int)instruction.Value, instruction);
                break;

            case Opcode.Select:
            case Opcode.SelectTyped:
            {
                Label keep = _il.DefineLabel();
                int width = FrameLayout.Width(type);
                int kept = top - 1 - (2 * width);
                Load(top - 1, i32);
                _il.Emit(OpCodes.Brtrue, keep);
                Load(top - 1 - width, type);
                _il.Emit(OpCodes.Stloc, Operand(kept, type));
                _il.MarkLabel(keep);
                _types[kept] = type;
                break;
            }

            case Opcode.LocalGet:
                Defer(top, type, Pending.Local, (ulong)index);
                break;
            case Opcode.LocalSet:
            case Opcode.LocalTee:
                Load(top - FrameLayout.Width(type), type);
                Discard(top - FrameLayout.Width(type));
                SaveAliases(index);
                _il.Emit(OpCodes.Stloc, _locals[index]);
                if (opcode == Opcode.LocalTee)
                {
                    Defer(top - FrameLayout.Width(type), type, Pending.Local, (ulong)index);
                }

                break;
            case Opcode.GlobalGet:
                GlobalGet(top, type, index);
                break;
            case Opcode.GlobalSet:
                GlobalSet(top - FrameLayout.Width(type), type, index);
                break;

            case Opcode.I32Const:
                Defer(top, i32, Pending.Constant, instruction.Value);
                break;
            case Opcode.I64Const:
                Defer(top, WasmValueType.I64, Pending.Constant, instruction.Value);
                break;
            case Opcode.F32Const:
                Defer(top, WasmValueType.F32, Pending.Constant, instruction.Value);
                break;
            case Opcode.F64Const:
                Defer(top, WasmValueType.F64, Pending.Constant, instruction.Value);
                break;

            case Opcode.MemorySize:
                _il.Emit(OpCodes.Ldloc, _memory!);
                _il.Emit(OpCodes.Ldlen);
                _il.Emit(OpCodes.Conv_I4);
                Int(WasmMemory.PageSize);
                _il.Emit(OpCodes.Div_Un);
                Push(top, i32);
                break;
            case Opcode.MemoryGrow:
                LoadStore();
                LoadInstance();
                Load(top - 1, i32);
                CallStore("GrowMemory");
                Push(top - 1, i32);
                ReloadMemory();
                break;

            case Opcode.RefNull:
                _il.Emit(OpCodes.Ldnull);
                Push(top, type);
                break;
            case Opcode.RefIsNull:
                Load(top - 1, type);
                _il.Emit(OpCodes.Ldnull);
                _il.Emit(OpCodes.Ceq);
                Push(top - 1, i32);
                break;
            case Opcode.RefFunc:
                LoadInstance();
                _il.Emit(OpCodes.Ldfld, typeof(WasmInstance).GetField(nameof(WasmInstance.Functions), Members)!);
                Int(index);
                _il.Emit(OpCodes.Ldelem_Ref);
                Push(top, WasmValueType.FuncRef);
                break;

            case Opcode.TableGet:
                Bulk(Op.TableGet, top - 1, [i32], type, index, 0);
                break;
            case Opcode.TableSet:
                Bulk(Op.TableSet, top - 2, [i32, type], default, index, 0);
                break;
            case Opcode.TableSize:
                Bulk(Op.TableSize, top, [], i32, index, 0);
                break;
            case Opcode.TableGrow:
                Bulk(Op.TableGrow, top - 2, [type, i32], i32, index, 0);
                break;
            case Opcode.TableFill:
                Bulk(Op.TableFill, top - 3, [i32, type, i32], default, index, 0);
                break;
            case Opcode.TableCopy:
                Bulk(Op.TableCopy, top - 3, [i32, i32, i32], default, index, instruction.Index2);
                break;
            case Opcode.TableInit:
                Bulk(Op.TableInit, top - 3, [i32, i32, i32], default, index, instruction.Index2);
                break;
            case Opcode.ElemDrop:
                Bulk(Op.ElemDrop, top, [], default, index, 0);
                break;
            case Opcode.MemoryInit:
                Bulk(Op.MemoryInit, top - 3, [i32, i32, i32], default, index, 0);
                break;
            case Opcode.DataDrop:
                Bulk(Op.DataDrop, top, [], default, index, 0);
                break;
            case Opcode.MemoryCopy:
                Bulk(Op.MemoryCopy, top - 3, [i32, i32, i32], default, 0, 0);
                break;
            case Opcode.MemoryFill:
                Bulk(Op.MemoryFill, top - 3, [i32, i32, i32], default, 0, 0);
                break;

            case >= Opcode.Vector and < (Opcode)0xFE0000:
                CompileVector(in instruction);
                break;

            default:
                if (!Simple(opcode, top))
                {
                    if (!Calls.ContainsKey(opcode))
                    {
                        throw new LeftInterpretedException();
                    }

                    Called(opcode, top, instruction.Value);
                }

                break;
        }
    }

    // Loads, stores and every other instruction with a method in Operations.
    private void Called(Opcode opcode, int top, ulong offset)
    {
        (MethodInfo method, WasmValueType[] operands, WasmValueType result) = Calls[opcode];
        bool memory = opcode is >= Opcode.I32Load and <= Opcode.I64Store32;
        int first = top - operands.Length;
        if (memory)
        {
            _il.Emit(OpCodes.Ldloc, _memory!);
        }

        for (int i = 0; i < operands.Length; i++)
        {
            Load(first + i, operands[i]);
            if (memory && i == 0)
            {
                Int((int)(uint)offset);
            }
        }

        EmitCall(method);
        if (result != default)
        {
            Leave(first, result);
        }
    }

    // The instructions that can follow one another without their operands reaching their locals.
    private static bool Defers(Opcode opcode) =>
        opcode is Opcode.Nop or Opcode.Drop or Opcode.LocalGet or Opcode.LocalSet or Opcode.LocalTee
            or Opcode.GlobalGet or Opcode.GlobalSet or Opcode.I32Const or Opcode.I64Const or Opcode.F32Const
            or Opcode.F64Const
        || FirstOperand(opcode, 2) != int.MinValue;

    // The slot of the operand that a numeric instruction, load or store puts on the IL stack first, so that it may be
    // there already; -1 when something goes under its operands, and int.MinValue for any other instruction.
    private static int FirstOperand(Opcode opcode, int top) => opcode switch
    {
        // A vector takes two slots, so one is never taken from the IL stack here: nothing leaves a vector there.
        Opcode.LocalSet or Opcode.LocalTee => top - 1,
        Opcode.GlobalGet or Opcode.GlobalSet => -1,
        Opcode.I32Eqz or Opcode.I64Eqz or Opcode.I32WrapI64 or Opcode.I64ExtendI32S or Opcode.I64ExtendI32U => top - 1,
        (>= Opcode.I32Eq and <= Opcode.I32GeU) or (>= Opcode.I64Eq and <= Opcode.F64Ge) or Opcode.I32Add
            or Opcode.I64Add or Opcode.I32Sub or Opcode.I64Sub or Opcode.I32Mul or Opcode.I64Mul or Opcode.I32And
            or Opcode.I64And or Opcode.I32Or or Opcode.I64Or or Opcode.I32Xor or Opcode.I64Xor or Opcode.I32Shl
            or Opcode.I64Shl or Opcode.I32ShrS or Opcode.I64ShrS or Opcode.I32ShrU or Opcode.I64ShrU => top - 2,
        _ => !Calls.TryGetValue(opcode, out var call) ? int.MinValue
            : opcode is >= Opcode.I32Load and <= Opcode.I64Store32 ? -1
            : top - call.Parameters.Length,
    };

    // Where an operand is while it is not in its local.
    private enum Pending : byte
    {
        None,
        Local,
        Constant,
    }

    private sealed class LeftInterpretedException : Exception;

    // A loop: where a turn goes, where it goes when work is due, and the operands its header holds.
    private sealed class LoopHeader(Label header, Label due, (int Slot, WasmValueType Type)[] operands)
    {
        public Label Header { get; } = header;

        public Label Due { get; } = due;

        public (int Slot, WasmValueType Type)[] Operands { get; } = operands;

        /// <summary>A branch goes back to it, so it has a block out of line.</summary>
        public bool Turns { get; set; }
    }

    private struct Block
    {
        /// <summary>A loop's header; any other block's end.</summary>
        public Label Label;
        public LoopHeader? Loop;
        public Label Else;
        public bool HasElse;

        /// <summary>Where what is raised directly inside is looked for.</summary>
        public Region? Inside;

        /// <summary>For a try or try_table, its own region, and the one around it.</summary>
        public Region? Own;
        public Region? Outer;

        /// <summary>For a try, the catch handler it is in.</summary>
        public Handler? Handler;
    }

    private readonly struct Sink(IlCompiler compiler) : IChargedSink
    {
        public void Charge() => compiler.Charge();

        public void BeginBody(in BodyInfo body) => compiler.Begin(body);

        public void Instruction(in InstructionInfo instruction) => compiler.Instruction(instruction);

        public void Block(in BlockInfo block)
        {
            compiler.Flush();
            compiler.BeginBlock(block);
        }

        public void Loop(in BlockInfo block)
        {
            compiler.Flush();
            compiler.BeginLoop(block);
        }

        public void If(in BlockInfo block) => compiler.BeginIf(block);

        public void Else(in BlockInfo block)
        {
            compiler.Flush();
            compiler.BeginElse(block);
        }

        public void End(in BlockInfo block)
        {
            compiler.Flush();
            compiler.EndBlock(block);
        }

        public void Branch(in BranchInfo branch)
        {
            compiler.Flush();
            compiler.Branch(branch);
        }

        public void BranchIf(int conditionSlot, in BranchInfo branch) => compiler.BranchIf(conditionSlot, branch);

        public void BranchTable(int selectorSlot, int targetCount) => compiler.BranchTable(selectorSlot, targetCount);

        public void BranchTableTarget(int index, in BranchInfo branch) => compiler.BranchTableTarget(index, branch);

        public void EndBody(int frameSlots)
        {
        }

        public void Try(in BlockInfo block)
        {
            compiler.Flush();
            compiler.BeginTry(block);
        }

        public void TryTable(in BlockInfo block)
        {
            compiler.Flush();
            compiler.BeginTryTable(block);
        }

        public void CatchClause(in CatchInfo clause) => compiler.CatchClause(clause);

        public void Catch(in BlockInfo block, int tagIndex, ReadOnlySpan<WasmValueType> values)
        {
            compiler.Flush();
            compiler.Catch(block, tagIndex, values);
        }

        public void Delegate(in BlockInfo block, int targetDepth)
        {
            compiler.Flush();
            compiler.Delegate(block, targetDepth);
        }
    }
}

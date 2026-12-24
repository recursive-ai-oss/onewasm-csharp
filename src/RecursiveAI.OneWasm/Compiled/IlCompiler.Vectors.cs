using System.Numerics;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.Intrinsics;
using RecursiveAI.OneWasm.Binary;
using RecursiveAI.OneWasm.Validation;
using RecursiveAI.OneWasm.Vectors;

namespace RecursiveAI.OneWasm.Runtime.Compiled;

// Vector instructions. A vector is a Vector128<byte> in an IL local, and two slots in a frame.
internal sealed partial class IlCompiler
{
    private static MethodInfo VectorHelper(string name) => Method(typeof(VectorOperations), name);

    // Every call a vector instruction makes is emitted here.
    private void EmitVectorCall(MethodInfo method) => _il.Emit(OpCodes.Call, method);

    private void CallVector(string name) => EmitVectorCall(VectorHelper(name));

    private void ReadVectorSlot(int slot)
    {
        SlotAddress(Stack, slot);
        _il.Emit(OpCodes.Ldelem_I8);
        SlotAddress(Stack, slot + 1);
        _il.Emit(OpCodes.Ldelem_I8);
        CallVector(nameof(VectorOperations.Join));
    }

    private void WriteVectorSlot(int slot, LocalBuilder value)
    {
        SlotAddress(Stack, slot);
        _il.Emit(OpCodes.Ldloc, value);
        CallVector(nameof(VectorOperations.Low));
        _il.Emit(OpCodes.Stelem_I8);
        SlotAddress(Stack, slot + 1);
        _il.Emit(OpCodes.Ldloc, value);
        CallVector(nameof(VectorOperations.High));
        _il.Emit(OpCodes.Stelem_I8);
    }

    private void VectorGlobalGet(int slot, int index)
    {
        Global(index);
        _il.Emit(OpCodes.Ldfld, Low);
        Global(index);
        _il.Emit(OpCodes.Ldfld, High);
        CallVector(nameof(VectorOperations.Join));
        Push(slot, WasmValueType.V128);
    }

    private void VectorGlobalSet(int slot, int index)
    {
        Global(index);
        Load(slot, WasmValueType.V128);
        CallVector(nameof(VectorOperations.SetGlobal));
    }

    private void VectorConstant(ulong low, ulong high)
    {
        _il.Emit(OpCodes.Ldc_I8, (long)low);
        _il.Emit(OpCodes.Ldc_I8, (long)high);
        CallVector(HasNaN(low) || HasNaN(high) ? nameof(VectorOperations.JoinOpaque) : nameof(VectorOperations.Join));
    }

    // Whether these eight bytes of a constant hold a NaN, read as f64 or as two f32.
    private static bool HasNaN(ulong half) =>
        double.IsNaN(BitConverter.UInt64BitsToDouble(half))
        || float.IsNaN(BitConverter.UInt32BitsToSingle((uint)half))
        || float.IsNaN(BitConverter.UInt32BitsToSingle((uint)(half >> 32)));

    // Turns the scalar on the IL stack into its bits.
    private void ToBits(WasmValueType type)
    {
        if (type == WasmValueType.F32)
        {
            EmitVectorCall(Helper(nameof(Operations.I32ReinterpretF32)));
        }
        else if (type == WasmValueType.F64)
        {
            EmitVectorCall(Helper(nameof(Operations.I64ReinterpretF64)));
        }

        CallVector(type == WasmValueType.I32 || type == WasmValueType.F32
            ? nameof(VectorOperations.Bits32)
            : nameof(VectorOperations.Bits64));
    }

    // Turns the bits on the IL stack into the scalar.
    private void FromBits(WasmValueType type)
    {
        if (type == WasmValueType.I32)
        {
            _il.Emit(OpCodes.Conv_I4);
        }
        else if (type == WasmValueType.F32)
        {
            _il.Emit(OpCodes.Conv_I4);
            EmitVectorCall(Helper(nameof(Operations.F32ReinterpretI32)));
        }
        else if (type == WasmValueType.F64)
        {
            EmitVectorCall(Helper(nameof(Operations.F64ReinterpretI64)));
        }
    }

    private void CompileVector(in InstructionInfo instruction)
    {
        VectorInstruction vector = VectorTable.Get((int)instruction.Opcode - (int)Opcode.Vector);
        ReadOnlySpan<WasmValueType> parameters = vector.Parameters;
        int first = instruction.Top - FrameLayout.Width(parameters);
        int lane = instruction.Index2;
        int size = 1 << vector.Align;
        if (vector.Shape is VectorShape.Load or VectorShape.Store or VectorShape.LoadLane or VectorShape.StoreLane)
        {
            _il.Emit(OpCodes.Ldloc, _memory!);
            Load(first, WasmValueType.I32);
            Int((int)(uint)instruction.Value);
        }

        // Every operand but the address is a vector, except where a shape says otherwise below.
        switch (vector.Shape)
        {
            case VectorShape.Load:
                CallVector($"Load{size}");
                EmitVectorCall(vector.Operation!.Method);
                break;
            case VectorShape.Store:
                Load(first + 1, WasmValueType.V128);
                CallVector(nameof(VectorOperations.Store16));
                break;
            case VectorShape.LoadLane or VectorShape.StoreLane:
                Load(first + 1, WasmValueType.V128);
                Int(lane);
                CallVector((vector.Shape == VectorShape.LoadLane ? "LoadLane" : "StoreLane") + size);
                break;
            case VectorShape.Const:
                VectorConstant(instruction.Value, instruction.High);
                break;
            case VectorShape.Shuffle:
                Load(first, WasmValueType.V128);
                Load(first + 2, WasmValueType.V128);
                VectorConstant(instruction.Value, instruction.High);
                Vector128<ulong> others =
                    (Vector128.Create(instruction.Value, instruction.High).AsByte() - Vector128.Create((byte)16)).AsUInt64();
                VectorConstant(others.GetElement(0), others.GetElement(1));
                CallVector(nameof(VectorOperations.Shuffle));
                break;
            case VectorShape.Splat:
                Load(first, vector.Scalar);
                ToBits(vector.Scalar);
                EmitVectorCall(vector.Operation!.Method);
                break;
            case VectorShape.Extract:
                Load(first, WasmValueType.V128);
                Int(lane);
                EmitVectorCall(vector.Operation!.Method);
                FromBits(vector.Scalar);
                break;
            case VectorShape.Replace:
                Load(first, WasmValueType.V128);
                Int(lane);
                Load(first + 2, vector.Scalar);
                ToBits(vector.Scalar);
                EmitVectorCall(vector.Operation!.Method);
                break;
            default:
                int slot = first;
                foreach (WasmValueType type in parameters)
                {
                    Load(slot, type);
                    slot += FrameLayout.Width(type);
                }

                EmitVectorCall(vector.Operation!.Method);
                break;
        }

        if (vector.Result != default)
        {
            Push(first, vector.Result);
        }
    }
}

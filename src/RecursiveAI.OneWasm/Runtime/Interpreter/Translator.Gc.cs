using RecursiveAI.OneWasm.Binary;
using RecursiveAI.OneWasm.Types;
using RecursiveAI.OneWasm.Validation;

namespace RecursiveAI.OneWasm.Runtime.Interpreter;

// Instructions on references: they all read their operands from the operands' own slots.
internal partial struct Translator
{
    private static int ParameterSlots(TypeDefinition type) => FrameLayout.Width(type.Function!.Parameters.AsSpan());

    private void Object(in InstructionInfo instruction)
    {
        int top = instruction.Top;
        int index = instruction.Index;
        Flush();
        switch (instruction.Opcode)
        {
            case Opcode.StructNew:
                Emit(Op.StructNew, top - _module.Types[index].Layout.Slots, index, 0);
                break;
            case Opcode.StructNewDefault:
                Emit(Op.StructNewDefault, top, index, 0);
                break;
            case Opcode.StructGet:
            case Opcode.StructGetS:
            case Opcode.StructGetU:
                Emit(Op.StructGet, top - 1, _module.Types[index].Layout.Offsets[instruction.Index2], Mode(instruction));
                break;
            case Opcode.StructSet:
                Emit(
                    Op.StructSet, top - ElementWidth(index, instruction.Index2) - 1,
                    _module.Types[index].Layout.Offsets[instruction.Index2], Mode(instruction));
                break;
            case Opcode.ArrayNew:
                Emit(Op.ArrayNew, top - ElementWidth(index, 0) - 1, index, 0);
                break;
            case Opcode.ArrayNewDefault:
                Emit(Op.ArrayNewDefault, top - 1, index, 0);
                break;
            case Opcode.ArrayNewFixed:
                Emit(
                    Op.ArrayNewFixed, top - ((int)instruction.Value * ElementWidth(index, 0)), index, (int)instruction.Value);
                break;
            case Opcode.ArrayNewData:
                Emit(Op.ArrayNewData, top - 2, index, instruction.Index2);
                break;
            case Opcode.ArrayNewElem:
                Emit(Op.ArrayNewElem, top - 2, index, instruction.Index2);
                break;
            case Opcode.ArrayGet:
            case Opcode.ArrayGetU:
                Emit(Op.ArrayGet, top - 2, 0, 0);
                break;
            case Opcode.ArrayGetS:
                Emit(Op.ArrayGet, top - 2, 0, 1);
                break;
            case Opcode.ArraySet:
                Emit(Op.ArraySet, top - ElementWidth(index, 0) - 2, 0, 0);
                break;
            case Opcode.ArrayLen:
                Emit(Op.ArrayLen, top - 1, 0, 0);
                break;
            case Opcode.ArrayFill:
                Emit(Op.ArrayFill, top - ElementWidth(index, 0) - 3, 0, 0);
                break;
            case Opcode.ArrayCopy:
                Emit(Op.ArrayCopy, top - 5, 0, 0);
                break;
            case Opcode.ArrayInitData:
                Emit(Op.ArrayInitData, top - 4, 0, instruction.Index2);
                break;
            case Opcode.ArrayInitElem:
                Emit(Op.ArrayInitElem, top - 4, 0, instruction.Index2);
                break;
            case Opcode.RefTest:
            case Opcode.RefTestNull:
                Emit(Op.RefTest, top - 1, index, instruction.ValueType.IsNullable ? 1 : 0);
                break;
            case Opcode.RefCast:
            case Opcode.RefCastNull:
                Emit(Op.RefCast, top - 1, index, instruction.ValueType.IsNullable ? 1 : 0);
                break;

            // The branches on a reference are a test into its slot's number half and a branch on that.
            case Opcode.BrOnCast:
            case Opcode.BrOnCastFail:
                Emit(
                    Op.RefTest, top - 1, index,
                    (instruction.ValueType.IsNullable ? 1 : 0) | (instruction.Opcode == Opcode.BrOnCastFail ? 2 : 0));
                break;
            case Opcode.BrOnNull:
                Emit(Op.RefIsNull, top - 1, top - 1, 0);
                break;
            case Opcode.BrOnNonNull:
                Emit(Op.RefIsNotNull, top - 1, 0, 0);
                break;

            case Opcode.RefAsNonNull:
                Emit(Op.RefAsNonNull, top - 1, 0, 0);
                break;
            case Opcode.RefEq:
                Emit(Op.RefEq, top - 2, 0, 0);
                break;
            case Opcode.RefI31:
                Emit(Op.RefI31, top - 1, 0, 0);
                break;
            case Opcode.I31GetS:
                Emit(Op.I31GetS, top - 1, 0, 0);
                break;
            case Opcode.I31GetU:
                Emit(Op.I31GetU, top - 1, 0, 0);
                break;

            // Between the any and extern hierarchies a reference stays the same object.
            default:
                break;
        }
    }

    private readonly int ElementWidth(int type, int field) => FrameLayout.Width(_module.Types[type].Fields[field].Type);

    private readonly int Mode(in InstructionInfo instruction) =>
        _module.Types[instruction.Index].Fields[instruction.Index2].Size
        | (instruction.Opcode == Opcode.StructGetS ? 0x100 : 0);
}

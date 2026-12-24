using System.Collections.Immutable;
using RecursiveAI.OneWasm.Binary;
using RecursiveAI.OneWasm.Types;

namespace RecursiveAI.OneWasm.Validation;

// The instructions behind the 0xFB prefix: structures, arrays, casts and i31 (specification sections
// "Aggregate Reference Instructions" and "Reference Instructions").
internal sealed partial class CodeWalker
{
    private void Gc<TSink>(ref TSink sink, Opcode opcode, int offset, bool live, int top)
        where TSink : struct, IBodySink
    {
        WasmValueType valueType = default;
        int index = 0;
        int index2 = 0;
        ulong value = 0;
        switch (opcode)
        {
            case Opcode.StructNew:
            case Opcode.StructNewDefault:
            {
                TypeDefinition type = CompositeType(CompositeKind.Struct, out index);
                if (opcode == Opcode.StructNew)
                {
                    // Once unreachable code has no operands left the rest match too: an instruction of a few bytes
                    // must not cost as much as its type has fields.
                    for (int i = type.Fields.Length - 1; i >= 0 && !OutOfOperands; i--)
                    {
                        Pop(type.Fields[i].Type);
                    }
                }
                else if (!type.IsDefaultable)
                {
                    throw Reader.Error("type mismatch: a field has no default", offset);
                }

                Push(new WasmValueType(type, true));
                break;
            }

            case Opcode.StructGet:
            case Opcode.StructGetS:
            case Opcode.StructGetU:
            case Opcode.StructSet:
            {
                TypeDefinition type = CompositeType(CompositeKind.Struct, out index);
                index2 = Index(type.Fields.Length, "unknown field");
                FieldType field = type.Fields[index2];
                valueType = field.Type;
                if (opcode == Opcode.StructSet)
                {
                    if (!field.Mutable)
                    {
                        throw Reader.Error("immutable field", offset);
                    }

                    Pop(valueType);
                    Pop(new WasmValueType(type, false));
                }
                else
                {
                    CheckPacked(field, opcode != Opcode.StructGet, offset);
                    Pop(new WasmValueType(type, false));
                    Push(valueType);
                }

                break;
            }

            case Opcode.ArrayNew:
            case Opcode.ArrayNewDefault:
            {
                TypeDefinition type = CompositeType(CompositeKind.Array, out index);
                valueType = type.Fields[0].Type;
                Pop(WasmValueType.I32);
                if (opcode == Opcode.ArrayNew)
                {
                    Pop(valueType);
                }
                else if (!valueType.IsDefaultable)
                {
                    throw Reader.Error("type mismatch: the element has no default", offset);
                }

                Push(new WasmValueType(type, true));
                break;
            }

            case Opcode.ArrayNewFixed:
            {
                TypeDefinition type = CompositeType(CompositeKind.Array, out index);
                valueType = type.Fields[0].Type;
                uint count = _reader.U32();

                // In unreachable code the stack gives any number of operands, so the count needs its own bound.
                if (count > WasmLimits.MaxFields)
                {
                    throw new WasmLimitException(
                        WasmLimitKind.Types, $"An array.new_fixed takes more than {WasmLimits.MaxFields} operands.");
                }

                for (uint i = 0; i < count && !OutOfOperands; i++)
                {
                    Pop(valueType);
                }

                value = count;
                Push(new WasmValueType(type, true));
                break;
            }

            case Opcode.ArrayNewData:
            case Opcode.ArrayNewElem:
            case Opcode.ArrayInitData:
            case Opcode.ArrayInitElem:
            {
                TypeDefinition type = CompositeType(CompositeKind.Array, out index);
                FieldType element = type.Fields[0];
                valueType = element.Type;
                bool init = opcode is Opcode.ArrayInitData or Opcode.ArrayInitElem;
                if (init && !element.Mutable)
                {
                    throw Reader.Error("immutable array", offset);
                }

                if (opcode is Opcode.ArrayNewData or Opcode.ArrayInitData)
                {
                    index2 = DataSegment();
                    if (valueType.IsReference)
                    {
                        throw Reader.Error("array type is not numeric or vector", offset);
                    }
                }
                else
                {
                    index2 = ElementSegment();
                    if (!_module.Elements.Type(index2).Matches(valueType))
                    {
                        throw Reader.Error("type mismatch", offset);
                    }
                }

                Pop(WasmValueType.I32);
                Pop(WasmValueType.I32);
                if (init)
                {
                    Pop(WasmValueType.I32);
                    Pop(new WasmValueType(type, false));
                }
                else
                {
                    Push(new WasmValueType(type, true));
                }

                break;
            }

            case Opcode.ArrayGet:
            case Opcode.ArrayGetS:
            case Opcode.ArrayGetU:
            case Opcode.ArraySet:
            case Opcode.ArrayFill:
            {
                TypeDefinition type = CompositeType(CompositeKind.Array, out index);
                FieldType element = type.Fields[0];
                valueType = element.Type;
                if (opcode is Opcode.ArraySet or Opcode.ArrayFill)
                {
                    if (!element.Mutable)
                    {
                        throw Reader.Error("immutable array", offset);
                    }

                    if (opcode == Opcode.ArrayFill)
                    {
                        Pop(WasmValueType.I32);
                    }

                    Pop(valueType);
                    Pop(WasmValueType.I32);
                    Pop(new WasmValueType(type, false));
                }
                else
                {
                    CheckPacked(element, opcode != Opcode.ArrayGet, offset);
                    Pop(WasmValueType.I32);
                    Pop(new WasmValueType(type, false));
                    Push(valueType);
                }

                break;
            }

            case Opcode.ArrayLen:
                Pop(WasmValueType.ArrayRef);
                Push(WasmValueType.I32);
                break;

            case Opcode.ArrayCopy:
            {
                TypeDefinition target = CompositeType(CompositeKind.Array, out index);
                TypeDefinition source = CompositeType(CompositeKind.Array, out index2);
                FieldType to = target.Fields[0];
                FieldType from = source.Fields[0];
                if (!to.Mutable)
                {
                    throw Reader.Error("immutable array", offset);
                }

                if (to.Size != from.Size || !from.Type.Matches(to.Type))
                {
                    throw Reader.Error("array types do not match", offset);
                }

                valueType = to.Type;
                Pop(WasmValueType.I32);
                Pop(WasmValueType.I32);
                Pop(new WasmValueType(source, false));
                Pop(WasmValueType.I32);
                Pop(new WasmValueType(target, false));
                break;
            }

            case Opcode.RefTest:
            case Opcode.RefTestNull:
            case Opcode.RefCast:
            case Opcode.RefCastNull:
            {
                valueType = CastType(nonNull: opcode is Opcode.RefTest or Opcode.RefCast, out index);
                Pop(new WasmValueType(valueType.Top));
                Push(opcode is Opcode.RefTest or Opcode.RefTestNull ? WasmValueType.I32 : valueType);
                break;
            }

            case Opcode.BrOnCast:
            case Opcode.BrOnCastFail:
                BranchOnCast(ref sink, opcode, offset, live);
                return;

            case Opcode.AnyConvertExtern:
            case Opcode.ExternConvertAny:
            {
                bool toAny = opcode == Opcode.AnyConvertExtern;
                WasmValueType from = Pop(toAny ? WasmValueType.ExternRef : WasmValueType.AnyRef);
                valueType = toAny ? WasmValueType.AnyRef : WasmValueType.ExternRef;
                // An unknown operand of unreachable code may be taken as non-null, which fits more uses.
                if (!from.IsNullable)
                {
                    valueType = valueType.AsNonNull();
                }

                Push(valueType);
                break;
            }

            case Opcode.RefI31:
                Pop(WasmValueType.I32);
                Push(WasmValueType.I31Ref.AsNonNull());
                break;

            default:
                Pop(WasmValueType.I31Ref);
                Push(WasmValueType.I32);
                break;
        }

        if (live)
        {
            sink.Instruction(new InstructionInfo
            {
                Opcode = opcode,
                Offset = offset,
                Top = top,
                ValueType = valueType,
                Index = index,
                Index2 = index2,
                Value = value,
            });
        }
    }

    private TypeDefinition CompositeType(CompositeKind kind, out int index)
    {
        index = Index(_module.Types.Length, "unknown type");
        TypeDefinition type = _module.Types[index];
        return type.Kind == kind ? type : throw _reader.Error("type mismatch: wrong kind of type");
    }

    // Packed fields are read with a signedness, the others without one.
    private static void CheckPacked(in FieldType field, bool signedness, int offset)
    {
        if (signedness != field.Size is 1 or 2)
        {
            throw Reader.Error(signedness ? "type mismatch: the field is not packed" : "type mismatch: the field is packed", offset);
        }
    }

    // The target of a test or cast; index is the type index, or minus the abstract heap type's byte.
    private WasmValueType CastType(bool nonNull, out int index)
    {
        (byte code, int type) = _reader.HeapType(_module.Types.Length);
        index = type < 0 ? -code : type;
        return type < 0 ? new WasmValueType(code, nonNull) : new WasmValueType(_module.Types[type], nonNull);
    }

    private void BranchOnCast<TSink>(ref TSink sink, Opcode opcode, int offset, bool live)
        where TSink : struct, IBodySink
    {
        byte flags = _reader.Byte();
        if (flags > 3)
        {
            throw Reader.Error("malformed cast flags", offset);
        }

        int depth = Label();
        WasmValueType from = CastType(nonNull: (flags & 1) == 0, out _);
        WasmValueType to = CastType(nonNull: (flags & 2) == 0, out int index);
        ImmutableArray<WasmValueType> types = LabelTypes(depth);

        // What is left when the cast fails: null is gone if the cast would have taken it.
        WasmValueType rest = to.IsNullable ? from.AsNonNull() : from;
        WasmValueType taken = opcode == Opcode.BrOnCast ? to : rest;
        if (!to.Matches(from) || types.Length == 0 || !taken.Matches(types[^1]))
        {
            throw Reader.Error("type mismatch", offset);
        }

        Pop(from);
        Push(taken);
        Pop(types.AsSpan());
        Push(types.AsSpan());
        if (live)
        {
            // The test leaves its i32 in the number half of the reference's own slot.
            Emit(ref sink, live, opcode, offset, Top, to, index);
            sink.BranchIf(Top - 1, BranchTo(depth));
        }

        Pop();
        Push(opcode == Opcode.BrOnCast ? rest : to);
    }
}

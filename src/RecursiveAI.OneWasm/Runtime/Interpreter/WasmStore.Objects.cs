using RecursiveAI.OneWasm.Binary;
using RecursiveAI.OneWasm.Runtime;
using RecursiveAI.OneWasm.Runtime.Interpreter;
using RecursiveAI.OneWasm.Types;

namespace RecursiveAI.OneWasm;

/// <content>Structures, arrays, casts and i31.</content>
public sealed partial class WasmStore
{
    internal RuntimeType RuntimeTypeOf(TypeDefinition definition)
    {
        if (!_types.TryGetValue(definition, out RuntimeType? type))
        {
            _typeCharge.Grow(96);
            _types.Add(definition, type = new RuntimeType(this, definition));
        }

        return type;
    }

    // ---- Making objects, for code and for constant expressions -----------------------------------------

    private WasmStruct NewStruct(RuntimeType type)
    {
        StructLayout layout = type.Definition.Layout;
        long bytes = WasmStruct.Bytes(layout);
        Count(Work.ForBytes(bytes));
        _heap.Charge(bytes);
        WasmStruct made = WasmStruct.Create(type, layout);
        _heap.Track(made, bytes);
        return made;
    }

    /// <summary>A structure whose fields are taken from slots in declaration order.</summary>
    internal WasmStruct NewStruct(RuntimeType type, ReadOnlySpan<ulong> numbers, ReadOnlySpan<object?> references)
    {
        WasmStruct made = NewStruct(type);
        TypeDefinition definition = type.Definition;
        int[] offsets = definition.Layout.Offsets;
        int slot = 0;
        for (int i = 0; i < offsets.Length; i++)
        {
            FieldType field = definition.Fields[i];
            if (field.Size == 0)
            {
                made.References[offsets[i]] = references[slot];
            }
            else
            {
                WriteField(made.Words, offsets[i], field.Size, numbers[slot..]);
            }

            slot += FrameLayout.Width(field.Type);
        }

        return made;
    }

    internal WasmStruct NewDefaultStruct(RuntimeType type) => NewStruct(type);

    /// <summary>An array of zeros or nulls.</summary>
    internal WasmArray NewArray(RuntimeType type, uint length)
    {
        int size = type.Definition.Fields[0].Size;
        long bytes = WasmArray.Bytes(length, size);
        if (length * (long)Math.Max(size, 1) > Array.MaxLength)
        {
            Traps.Limit(WasmLimitKind.Memory, "An array is larger than the engine can hold.");
        }

        Count(Work.ForBytes(bytes));
        _heap.Charge(bytes);
        WasmArray made;
        try
        {
            made = size == 0 ? new ReferenceArray(type, (int)length) : new NumberArray(type, size, (int)length);
        }
        catch (OutOfMemoryException)
        {
            throw new WasmLimitException(WasmLimitKind.Memory, "An array could not be allocated.");
        }

        _heap.Track(made, bytes);
        return made;
    }

    /// <summary>An array with every element set to the value in the slots.</summary>
    internal WasmArray NewArray(RuntimeType type, uint length, ReadOnlySpan<ulong> number, object? reference)
    {
        WasmArray made = NewArray(type, length);
        Fill(made, 0, (int)length, number, reference);
        return made;
    }

    /// <summary>An array of the values in the slots.</summary>
    internal WasmArray NewFixedArray(
        RuntimeType type, int length, ReadOnlySpan<ulong> numbers, ReadOnlySpan<object?> references)
    {
        WasmArray made = NewArray(type, (uint)length);
        if (made is ReferenceArray items)
        {
            references[..length].CopyTo(items.Items);
        }
        else
        {
            var array = (NumberArray)made;
            int width = array.Size == 16 ? 2 : 1;
            for (int i = 0; i < length; i++)
            {
                array.Set(i, numbers[(i * width)..]);
            }
        }

        return made;
    }

    internal object NewI31(int number)
    {
        int value = (number << 1) >> 1;
        if (I31.Shared(value) is { } shared)
        {
            return shared;
        }

        _heap.Charge(I31.Bytes);
        var made = new I31(value);
        _heap.Track(made, I31.Bytes);
        return made;
    }

    // ---- Fields and elements ---------------------------------------------------------------------------

    private static void WriteField(Span<ulong> words, int offset, int size, ReadOnlySpan<ulong> slot)
    {
        int word = offset >> 3;
        if (size >= 8)
        {
            words[word] = slot[0];
            if (size == 16)
            {
                words[word + 1] = slot[1];
            }

            return;
        }

        int shift = (offset & 7) * 8;
        ulong mask = (1UL << (size * 8)) - 1;
        words[word] = (words[word] & ~(mask << shift)) | ((slot[0] & mask) << shift);
    }

    private static void StructGet(Span<ulong> f, object?[] references, int fp, in Instruction i)
    {
        if (references[fp + i.A] is not WasmStruct from)
        {
            Traps.Throw(WasmTrapKind.NullReference);
            return;
        }

        int size = i.C & 0xFF;
        int offset = i.B;
        switch (size)
        {
            case 0:
                references[fp + i.A] = from.References[offset];
                break;
            case 4:
                f[i.A] = (uint)(from.Words[offset >> 3] >> ((offset & 7) * 8));
                break;
            case 8:
                f[i.A] = from.Words[offset >> 3];
                break;
            case 16:
                Span<ulong> words = from.Words;
                f[i.A] = words[offset >> 3];
                f[i.A + 1] = words[(offset >> 3) + 1];
                break;
            default:
                // A packed field: the value is shifted to the top and back down, with or without its sign.
                int high = (int)((uint)(from.Words[offset >> 3] >> ((offset & 7) * 8)) << (32 - (size * 8)));
                f[i.A] = i.C >= 0x100 ? (uint)(high >> (32 - (size * 8))) : (uint)high >> (32 - (size * 8));
                break;
        }
    }

    private static void StructSet(Span<ulong> f, object?[] references, int fp, in Instruction i)
    {
        if (references[fp + i.A] is not WasmStruct to)
        {
            Traps.Throw(WasmTrapKind.NullReference);
            return;
        }

        if (i.C == 0)
        {
            to.References[i.B] = references[fp + i.A + 1];
        }
        else
        {
            WriteField(to.Words, i.B, i.C, f[(i.A + 1)..]);
        }
    }

    private static void ArrayGet(Span<ulong> f, object?[] references, int fp, in Instruction i)
    {
        WasmArray array = Elements(references[fp + i.A], (uint)f[i.A + 1], 1, WasmTrapKind.ArrayOutOfBounds);
        int index = (int)f[i.A + 1];
        if (array is ReferenceArray items)
        {
            references[fp + i.A] = items.Items[index];
        }
        else
        {
            ((NumberArray)array).Get(index, f[i.A..], i.C != 0);
        }
    }

    private static void ArraySet(Span<ulong> f, object?[] references, int fp, in Instruction i)
    {
        WasmArray array = Elements(references[fp + i.A], (uint)f[i.A + 1], 1, WasmTrapKind.ArrayOutOfBounds);
        int index = (int)f[i.A + 1];
        if (array is ReferenceArray items)
        {
            items.Items[index] = references[fp + i.A + 2];
        }
        else
        {
            ((NumberArray)array).Set(index, f[(i.A + 2)..]);
        }
    }

    // The array, after checking that it is one and holds the range.
    private static WasmArray Elements(object? reference, uint start, uint count, WasmTrapKind outside)
    {
        if (reference is not WasmArray array)
        {
            Traps.Throw(WasmTrapKind.NullReference);
            return null!;
        }

        if ((ulong)start + count > (ulong)array.Length)
        {
            Traps.Throw(outside);
        }

        return array;
    }

    private void Fill(WasmArray array, int start, int count, ReadOnlySpan<ulong> number, object? reference)
    {
        if (array is ReferenceArray items)
        {
            if (reference is not null || start != 0 || count != items.Length)
            {
                FillInSteps(items.Items.AsSpan(start, count), reference);
            }

            return;
        }

        var numbers = (NumberArray)array;
        int size = numbers.Size;
        Span<byte> target = numbers.Data.AsSpan(start * size, count * size);
        if (size == 1)
        {
            FillInSteps(target, (byte)number[0]);
        }
        else if (count != 0)
        {
            // The first element, then what is filled so far again and again.
            numbers.Set(start, number);
            int step = Work.Step<byte>();
            for (int filled = size; filled < target.Length;)
            {
                int length = Math.Min(Math.Min(filled, step), target.Length - filled);
                Count(Work.ForBytes(length));
                target[..length].CopyTo(target[filled..]);
                filled += length;
            }
        }
    }

    // Copies part of a data segment into an array, as array.new_data and array.init_data do.
    private void CopyData(WasmInstance instance, int segment, uint from, NumberArray array, uint to, uint count)
    {
        ModuleData data = instance.Module.Data;
        ByteRange bytes = data.Data[segment].Bytes;
        int available = instance.DroppedData[segment] ? 0 : bytes.Length;
        ulong length = (ulong)count * (uint)array.Size;
        if (from + length > (ulong)available)
        {
            Traps.Throw(WasmTrapKind.MemoryOutOfBounds);
        }

        CopyInSteps<byte>(
            data.Bytes.AsSpan(bytes.Offset + (int)from, (int)length),
            array.Data.AsSpan((int)to * array.Size, (int)length));
    }

    // ---- Everything else -------------------------------------------------------------------------------

    private void Object(WasmInstance instance, in Instruction i, Span<ulong> f, int fp)
    {
        // The threads proposal's operations come last in Op and are handed on from here, which leaves the dispatch
        // loop as it was. None of them replaces the stack or an ordinary memory.
        if (i.Op >= Op.Atomic)
        {
            if (i.Op == Op.Atomic)
            {
                Atomic(instance, in i, fp);
            }
            else
            {
                SharedAccess(instance, in i, f);
            }

            return;
        }

        // Reads and writes allocate nothing, so they have nothing to retry.
        if (i.Op <= Op.ArraySet)
        {
            ObjectInstruction(instance, in i, f, fp);
            return;
        }

        try
        {
            ObjectInstruction(instance, in i, f, fp);
        }
        catch (WasmLimitException refused) when (refused.Kind == WasmLimitKind.Memory && ForgetDeadReferences(instance, fp, in i))
        {
            // Refused while returned frames still held objects: without them there may be room.
            ObjectInstruction(instance, in i, f, fp);
        }
    }

    // Above an allocating instruction's operands nothing is live, but calls that have returned leave references
    // there. Says whether it dropped any.
    private bool ForgetDeadReferences(WasmInstance instance, int fp, in Instruction i)
    {
        int operands = i.Op switch
        {
            Op.StructNew => instance.Types[i.B]!.Definition.Layout.Slots,
            Op.ArrayNewFixed => 2 * i.C,
            _ => 3,
        };
        long from = (long)fp + i.A + operands;
        if (from >= _highWater || _references.AsSpan((int)from, _highWater - (int)from).IndexOfAnyExcept((object?)null) < 0)
        {
            return false;
        }

        Array.Clear(_references, (int)from, _highWater - (int)from);
        _account.CollectAgain();
        return true;
    }

    private void ObjectInstruction(WasmInstance instance, in Instruction i, Span<ulong> f, int fp)
    {
        object?[] references = _references;
        int slot = fp + i.A;
        switch (i.Op)
        {
            case Op.StructGet:
                StructGet(f, references, fp, in i);
                break;
            case Op.StructSet:
                StructSet(f, references, fp, in i);
                break;
            case Op.ArrayGet:
                ArrayGet(f, references, fp, in i);
                break;
            case Op.ArraySet:
                ArraySet(f, references, fp, in i);
                break;
            case Op.StructNew:
                {
                    RuntimeType type = instance.Types[i.B]!;
                    int slots = type.Definition.Layout.Slots;
                    references[slot] = NewStruct(type, f.Slice(i.A, slots), references.AsSpan(slot, slots));
                    break;
                }

            case Op.StructNewDefault:
                references[slot] = NewStruct(instance.Types[i.B]!);
                break;
            case Op.ArrayNew:
                {
                    RuntimeType type = instance.Types[i.B]!;
                    int width = FrameLayout.Width(type.Definition.Fields[0].Type);
                    references[slot] = NewArray(type, (uint)f[i.A + width], f[i.A..], references[slot]);
                    break;
                }

            case Op.ArrayNewDefault:
                references[slot] = NewArray(instance.Types[i.B]!, (uint)f[i.A]);
                break;
            case Op.ArrayNewFixed:
                references[slot] = NewFixedArray(instance.Types[i.B]!, i.C, f[i.A..], references.AsSpan(slot));
                break;
            case Op.ArrayNewData:
                {
                    RuntimeType type = instance.Types[i.B]!;
                    uint from = (uint)f[i.A];
                    uint count = (uint)f[i.A + 1];

                    // Checked before the array is made, so that an impossible length is the trap and no more.
                    ModuleData data = instance.Module.Data;
                    int available = instance.DroppedData[i.C] ? 0 : data.Data[i.C].Bytes.Length;
                    if (from + ((ulong)count * (uint)type.Definition.Fields[0].Size) > (ulong)available)
                    {
                        Traps.Throw(WasmTrapKind.MemoryOutOfBounds);
                    }

                    var made = (NumberArray)NewArray(type, count);
                    CopyData(instance, i.C, from, made, 0, count);
                    references[slot] = made;
                    break;
                }

            case Op.ArrayNewElem:
                {
                    Span<object?> source = Range(instance.ElementSegments[i.C], (uint)f[i.A], (uint)f[i.A + 1]);
                    var made = (ReferenceArray)NewArray(instance.Types[i.B]!, (uint)source.Length);
                    CopyInSteps<object?>(source, made.Items);
                    references[slot] = made;
                    break;
                }

            case Op.ArrayLen:
                f[i.A] = (uint)Elements(references[slot], 0, 0, WasmTrapKind.ArrayOutOfBounds).Length;
                break;
            case Op.ArrayFill:
                {
                    // The reference, the offset, the value and the count.
                    int width = references[slot] is NumberArray { Size: 16 } ? 2 : 1;
                    uint start = (uint)f[i.A + 1];
                    uint count = (uint)f[i.A + 2 + width];
                    WasmArray array = Elements(references[slot], start, count, WasmTrapKind.ArrayOutOfBounds);
                    if (array is ReferenceArray items)
                    {
                        FillInSteps(items.Items.AsSpan((int)start, (int)count), references[slot + 2]);
                    }
                    else
                    {
                        Fill(array, (int)start, (int)count, f[(i.A + 2)..], null);
                    }

                    break;
                }

            case Op.ArrayCopy:
                {
                    uint to = (uint)f[i.A + 1];
                    uint from = (uint)f[i.A + 3];
                    uint count = (uint)f[i.A + 4];
                    if (references[slot] is null || references[slot + 2] is null)
                    {
                        Traps.Throw(WasmTrapKind.NullReference);
                    }

                    WasmArray target = Elements(references[slot], to, count, WasmTrapKind.ArrayOutOfBounds);
                    WasmArray source = Elements(references[slot + 2], from, count, WasmTrapKind.ArrayOutOfBounds);
                    if (target is ReferenceArray items)
                    {
                        CopyInSteps<object?>(
                            ((ReferenceArray)source).Items.AsSpan((int)from, (int)count), items.Items.AsSpan((int)to, (int)count));
                    }
                    else
                    {
                        var numbers = (NumberArray)target;
                        int size = numbers.Size;
                        CopyInSteps<byte>(
                            ((NumberArray)source).Data.AsSpan((int)from * size, (int)count * size),
                            numbers.Data.AsSpan((int)to * size, (int)count * size));
                    }

                    break;
                }

            case Op.ArrayInitData:
                {
                    uint to = (uint)f[i.A + 1];
                    uint count = (uint)f[i.A + 3];
                    var array = (NumberArray)Elements(references[slot], to, count, WasmTrapKind.ArrayOutOfBounds);
                    CopyData(instance, i.C, (uint)f[i.A + 2], array, to, count);
                    break;
                }

            case Op.ArrayInitElem:
                {
                    uint to = (uint)f[i.A + 1];
                    uint count = (uint)f[i.A + 3];
                    var array = (ReferenceArray)Elements(references[slot], to, count, WasmTrapKind.ArrayOutOfBounds);
                    Span<object?> source = Range(instance.ElementSegments[i.C], (uint)f[i.A + 2], count);
                    CopyInSteps<object?>(source, array.Items.AsSpan((int)to, (int)count));
                    break;
                }

            case Op.RefTest:
                f[i.A] = Passes(instance, references[slot], i.B, (i.C & 1) != 0) != ((i.C & 2) != 0) ? 1UL : 0;
                break;
            case Op.RefCast:
                if (!Passes(instance, references[slot], i.B, i.C != 0))
                {
                    Traps.Throw(WasmTrapKind.CastFailure);
                }

                break;
            case Op.RefIsNotNull:
                f[i.A] = references[slot] is null ? 0UL : 1;
                break;
            case Op.RefAsNonNull:
                if (references[slot] is null)
                {
                    Traps.Throw(WasmTrapKind.NullReference);
                }

                break;
            case Op.RefEq:
                f[i.A] = Casts.Same(references[slot], references[slot + 1]) ? 1UL : 0;
                break;
            case Op.RefI31:
                references[slot] = NewI31((int)f[i.A]);
                break;
            case Op.I31GetS:
            case Op.I31GetU:
                {
                    if (references[slot] is not I31 number)
                    {
                        Traps.Throw(WasmTrapKind.NullReference);
                        return;
                    }

                    f[i.A] = i.Op == Op.I31GetS ? (uint)number.Value : (uint)number.Value & 0x7FFF_FFFF;
                    break;
                }

            default:
                throw new InvalidOperationException($"No such operation: {i.Op}.");
        }
    }

    private static bool Passes(WasmInstance instance, object? value, int type, bool nullable) => type < 0
        ? Casts.Is(value, (byte)-type, null, nullable)
        : Casts.Is(value, 0, instance.Module.Data.Types[type], nullable);
}

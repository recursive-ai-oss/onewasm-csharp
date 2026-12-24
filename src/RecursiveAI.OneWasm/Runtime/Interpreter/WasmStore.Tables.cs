using RecursiveAI.OneWasm.Binary;
using RecursiveAI.OneWasm.Runtime;
using RecursiveAI.OneWasm.Runtime.Interpreter;
using RecursiveAI.OneWasm.Types;

namespace RecursiveAI.OneWasm;

/// <content>Indirect calls, tables and bulk memory.</content>
public sealed partial class WasmStore
{
    private static WasmFunction IndirectCallee(WasmInstance instance, int table, uint index, int type)
    {
        Span<object?> elements = instance.Tables[table].Elements;
        if (index >= (uint)elements.Length)
        {
            Traps.Throw(WasmTrapKind.UndefinedElement);
        }

        var function = (WasmFunction?)elements[(int)index];
        if (function is null)
        {
            Traps.Throw(WasmTrapKind.UninitializedElement);
        }

        // Most calls name the function's own type; a supertype of it is allowed too.
        TypeDefinition expected = instance.Module.Data.Types[type];
        if (function!.DefinedType != expected && !function.DefinedType.IsSubtypeOf(expected))
        {
            Traps.Throw(WasmTrapKind.IndirectCallTypeMismatch);
        }

        return function;
    }

    private static WasmFunction Referenced(object? reference)
    {
        if (reference is not WasmFunction function)
        {
            Traps.Throw(WasmTrapKind.NullReference);
            return null!;
        }

        return function;
    }

    private void Bulk(WasmInstance instance, in Instruction instruction, int fp)
    {
        int slot = fp + instruction.A;
        int index = instruction.B;
        switch (instruction.Op)
        {
            case Op.Atomic:
                Atomic(instance, in instruction, fp);
                break;

            case Op.Vector:
                Vector(instance, in instruction, fp);
                break;

            case Op.TableGet:
                {
                    Span<object?> table = Range(instance.Tables[index].Elements, (uint)_stack[slot], 1);
                    _references[slot] = table[0];
                    break;
                }

            case Op.TableSet:
                Range(instance.Tables[index].Elements, (uint)_stack[slot], 1)[0] = _references[slot + 1];
                break;
            case Op.TableSize:
                _stack[slot] = (uint)instance.Tables[index].Length;
                break;
            case Op.TableGrow:
                {
                    uint delta = (uint)_stack[slot + 1];
                    WasmTable table = instance.Tables[index];
                    if (delta <= Limits.MaxTableElements - table.Length)
                    {
                        Count(Work.ForElements(delta));
                    }

                    _stack[slot] = (uint)table.GrowElements(delta, _references[slot]);
                    break;
                }

            case Op.TableFill:
                FillInSteps(
                    Range(instance.Tables[index].Elements, (uint)_stack[slot], (uint)_stack[slot + 2]), _references[slot + 1]);
                break;
            case Op.TableCopy:
                {
                    uint count = (uint)_stack[slot + 2];
                    Span<object?> source = Range(instance.Tables[instruction.C].Elements, (uint)_stack[slot + 1], count);
                    CopyInSteps(source, Range(instance.Tables[index].Elements, (uint)_stack[slot], count));
                    break;
                }

            case Op.TableInit:
                {
                    uint count = (uint)_stack[slot + 2];
                    Span<object?> source = Range(instance.ElementSegments[index], (uint)_stack[slot + 1], count);
                    CopyInSteps(source, Range(instance.Tables[instruction.C].Elements, (uint)_stack[slot], count));
                    break;
                }

            case Op.ElemDrop:
                instance.ElementSegments[index] = [];
                break;
            case Op.MemoryInit:
                {
                    uint count = (uint)_stack[slot + 2];
                    ModuleData data = instance.Module.Data;
                    ByteRange bytes = data.Data[index].Bytes;
                    Span<byte> segment = data.Bytes.AsSpan(bytes.Offset, instance.DroppedData[index] ? 0 : bytes.Length);
                    Span<byte> source = Range(segment, (uint)_stack[slot + 1], count);
                    CopyInSteps(source, Range(instance.MemoryBytes, (uint)_stack[slot], count));
                    break;
                }

            case Op.DataDrop:
                instance.DroppedData[index] = true;
                break;
            case Op.MemoryCopy:
                {
                    uint count = (uint)_stack[slot + 2];
                    Span<byte> memory = instance.MemoryBytes;
                    Span<byte> source = Range(memory, (uint)_stack[slot + 1], count);
                    CopyInSteps(source, Range(memory, (uint)_stack[slot], count));
                    break;
                }

            case Op.MemoryFill:
                FillInSteps(
                    Range(instance.MemoryBytes, (uint)_stack[slot], (uint)_stack[slot + 2]), (byte)_stack[slot + 1]);
                break;
            default:
                throw new InvalidOperationException($"No such operation: {instruction.Op}.");
        }
    }

    // Long operations go a step at a time, each charged before it is done, so that Terminate, the budget, the
    // checkpoint and the time limit act during them. The whole range was checked first, as the specification
    // requires; only a limit can leave it half done.
    private void FillInSteps<T>(Span<T> target, T value)
    {
        int step = Work.Step<T>();
        for (int at = 0; at < target.Length; at += step)
        {
            Span<T> part = target.Slice(at, Math.Min(step, target.Length - at));
            Count(Work.For<T>(part.Length));
            part.Fill(value);
        }
    }

    // The ranges may overlap: the steps then go from the end that is read before it is written.
    private void CopyInSteps<T>(ReadOnlySpan<T> source, Span<T> target)
    {
        int step = Work.Step<T>();
        bool backwards = source.Overlaps(target, out int distance) && distance > 0;
        for (int done = 0; done < source.Length; done += step)
        {
            int length = Math.Min(step, source.Length - done);
            int at = backwards ? source.Length - done - length : done;
            Count(Work.For<T>(length));
            source.Slice(at, length).CopyTo(target[at..]);
        }
    }

    private static Span<T> Range<T>(Span<T> span, uint start, uint length)
    {
        if ((ulong)start + length > (ulong)span.Length)
        {
            Traps.Throw(typeof(T) == typeof(byte) ? WasmTrapKind.MemoryOutOfBounds : WasmTrapKind.TableOutOfBounds);
        }

        return span.Slice((int)start, (int)length);
    }
}

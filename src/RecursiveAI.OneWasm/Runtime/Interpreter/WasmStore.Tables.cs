using RecursiveAI.OneWasm.Binary;
using RecursiveAI.OneWasm.Runtime;
using RecursiveAI.OneWasm.Runtime.Interpreter;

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

        if (function!.TypeId != instance.TypeIds[type])
        {
            Traps.Throw(WasmTrapKind.IndirectCallTypeMismatch);
        }

        return function;
    }

    private void Bulk(WasmInstance instance, in Instruction instruction, int fp)
    {
        int slot = fp + instruction.A;
        int index = instruction.B;
        switch (instruction.Op)
        {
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
                Count();
                _stack[slot] = (uint)instance.Tables[index].GrowElements((uint)_stack[slot + 1], _references[slot]);
                break;
            case Op.TableFill:
                Count();
                Range(instance.Tables[index].Elements, (uint)_stack[slot], (uint)_stack[slot + 2]).Fill(_references[slot + 1]);
                break;
            case Op.TableCopy:
                {
                    Count();
                    uint count = (uint)_stack[slot + 2];
                    Span<object?> source = Range(instance.Tables[instruction.C].Elements, (uint)_stack[slot + 1], count);
                    source.CopyTo(Range(instance.Tables[index].Elements, (uint)_stack[slot], count));
                    break;
                }

            case Op.TableInit:
                {
                    Count();
                    uint count = (uint)_stack[slot + 2];
                    Span<object?> source = Range(instance.ElementSegments[index], (uint)_stack[slot + 1], count);
                    source.CopyTo(Range(instance.Tables[instruction.C].Elements, (uint)_stack[slot], count));
                    break;
                }

            case Op.ElemDrop:
                instance.ElementSegments[index] = [];
                break;
            case Op.MemoryInit:
                {
                    Count();
                    uint count = (uint)_stack[slot + 2];
                    ModuleData data = instance.Module.Data;
                    ByteRange bytes = data.Data[index].Bytes;
                    Span<byte> segment = data.Bytes.AsSpan(bytes.Offset, instance.DroppedData[index] ? 0 : bytes.Length);
                    Span<byte> source = Range(segment, (uint)_stack[slot + 1], count);
                    source.CopyTo(Range(instance.MemoryBytes.AsSpan(), (uint)_stack[slot], count));
                    break;
                }

            case Op.DataDrop:
                instance.DroppedData[index] = true;
                break;
            case Op.MemoryCopy:
                {
                    Count();
                    uint count = (uint)_stack[slot + 2];
                    Span<byte> memory = instance.MemoryBytes;
                    Span<byte> source = Range(memory, (uint)_stack[slot + 1], count);
                    source.CopyTo(Range(memory, (uint)_stack[slot], count));
                    break;
                }

            case Op.MemoryFill:
                Count();
                Range(instance.MemoryBytes.AsSpan(), (uint)_stack[slot], (uint)_stack[slot + 2]).Fill((byte)_stack[slot + 1]);
                break;
            default:
                throw new InvalidOperationException($"No such operation: {instruction.Op}.");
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

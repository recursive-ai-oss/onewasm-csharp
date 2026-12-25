using RecursiveAI.OneWasm.Binary;
using RecursiveAI.OneWasm.Runtime;
using RecursiveAI.OneWasm.Types;
using RecursiveAI.OneWasm.Validation;

namespace RecursiveAI.OneWasm;

/// <content>Instantiation (specification section "Instantiation").</content>
public sealed partial class WasmStore
{
    private WasmInstance Link(WasmModule module, IReadOnlyList<WasmExtern> imports)
    {
        ThrowIfTerminated();
        ModuleData data = module.Data;
        var charge = new Charge(_account);
        charge.Grow(InstanceBytes(data));
        var instance = new WasmInstance(this, module, charge);
        // Constant expressions may make objects, which counts as work.
        if (_entries == 0)
        {
            StartClock();
        }

        // A module can declare millions of things to make here, so each is counted and the loops can be stopped.
        CodeWalker walker = ConstantEvaluator.Walker(instance);
        for (int i = 0; i < data.Types.Length; i++)
        {
            walker.Count(CodeWalker.ItemSteps);
            if (data.Types[i].Kind != CompositeKind.Function)
            {
                instance.Types[i] = RuntimeTypeOf(data.Types[i]);
            }
        }

        int functions = 0;
        int tables = 0;
        int memories = 0;
        int globals = 0;
        int tags = 0;
        for (int i = 0; i < data.Imports.Length; i++)
        {
            walker.Count(CodeWalker.ItemSteps);
            ImportEntry entry = data.Imports[i];
            WasmExtern value = imports[i] ?? throw new WasmLinkException($"Missing import: {entry.Module}.{entry.Name}.");
            TypeDefinition? wantedType = entry.Type switch
            {
                WasmFunctionType => data.Types[data.FunctionTypes[functions]],
                WasmTagType => data.Types[data.Tags[tags]],
                _ => null,
            };
            if (value.Store != this || !Matches(value, entry.Type, wantedType))
            {
                string reason = value.Store != this ? "belongs to another store" : "has the wrong type";
                throw new WasmLinkException($"The import {entry.Module}.{entry.Name} {reason}.");
            }

            switch (value)
            {
                case WasmFunction function:
                    instance.Functions[functions++] = function;
                    break;
                case WasmTable table:
                    instance.Tables[tables++] = table;
                    break;
                case WasmMemory memory:
                    instance.Memories[memories++] = memory;
                    break;
                case WasmGlobal global:
                    instance.Globals[globals++] = global;
                    break;
                case WasmTag tag:
                    instance.Tags[tags++] = tag;
                    break;
            }
        }

        for (; tags < instance.Tags.Length; tags++)
        {
            walker.Count(CodeWalker.ItemSteps);

            // Its charge is part of the instance's, which lasts as long as any of these tags.
            instance.Tags[tags] = new WasmTag(this, data.TagType(data.Tags[tags]))
            {
                Charge = charge,
            };
        }

        for (; functions < instance.Functions.Length; functions++)
        {
            walker.Count(CodeWalker.ItemSteps);
            int type = data.FunctionTypes[functions];
            instance.Functions[functions] = new WasmFunction(this, data.Types[type].Function!, functions)
            {
                Instance = instance,
                DefinedType = data.Types[type],
            };
        }

        for (; globals < instance.Globals.Length; globals++)
        {
            GlobalEntry entry = data.Globals[globals];
            WasmValue value = ConstantEvaluator.Evaluate(instance, entry.Initializer, entry.Type.ValueType, walker);
            // Its charge is part of the instance's, which lasts as long as any of these globals.
            instance.Globals[globals] = new WasmGlobal(this, entry.Type)
            {
                Low = value.RawLow,
                High = value.RawHigh,
                Reference = value.Reference,
                Charge = charge,
            };
        }

        for (; memories < instance.Memories.Length; memories++)
        {
            instance.Memories[memories] = CreateMemory(data.Memories[memories]);
        }

        instance.Memory = instance.Memories.Length == 0 ? null : instance.Memories[0];

        for (; tables < instance.Tables.Length; tables++)
        {
            WasmTableType type = data.Tables[tables];

            // A module can declare 100,000 tables of 100,000 elements.
            Count(1 + Work.ForElements((long)Math.Min(type.Minimum, (ulong)Limits.MaxTableElements)));
            ByteRange initializer = data.TableInitializers[tables];
            WasmValue initial = initializer.Length == 0
                ? WasmValue.Default(type.ElementType)
                : ConstantEvaluator.Evaluate(instance, initializer, type.ElementType, walker);
            instance.Tables[tables] = CreateTable(type, initial);
        }

        instance.SetExports(Array.ConvertAll(data.Exports, export =>
        {
            walker.Count(CodeWalker.ItemSteps);
            return new WasmExport(export.Name, export.Kind switch
            {
                WasmExternalKind.Function => instance.Functions[export.Index],
                WasmExternalKind.Table => instance.Tables[export.Index],
                WasmExternalKind.Memory => instance.Memories[export.Index],
                WasmExternalKind.Tag => instance.Tags[export.Index],
                _ => (WasmExtern)instance.Globals[export.Index],
            });
        }), walker);

        InitializeTables(instance, walker);
        InitializeMemory(instance, walker);
        if (data.StartFunction >= 0)
        {
            Invoke(instance.Functions[data.StartFunction], [], []);
        }

        return instance;
    }

    // About what the objects and arrays of an instance take, charged before any is made. Memories and tables
    // charge their contents themselves.
    private static long InstanceBytes(ModuleData data)
    {
        long bytes = 256
            + (8L * data.FunctionTypes.Length) + (80L * (data.FunctionTypes.Length - data.ImportedFunctionCount))
            + (8L * data.Globals.Length) + (64L * (data.Globals.Length - data.ImportedGlobalCount))
            + (8L * data.Tables.Length) + (96L * (data.Tables.Length - data.ImportedTableCount))
            + (8L * data.Memories.Length) + (96L * (data.Memories.Length - data.ImportedMemoryCount))
            + (8L * data.Types.Length) + (96L * data.Exports.Length) + data.Data.Length
            + (8L * data.Tags.Length) + (96L * (data.Tags.Length - data.ImportedTagCount));

        // The references of a segment that is not passive are dropped during instantiation.
        bytes += (32L * data.Elements.Length) + (8L * data.Elements.PassiveEntries);

        return bytes;
    }

    // Import matching (specification section "Import Subtyping").
    private static bool Matches(WasmExtern value, WasmExternType required, TypeDefinition? function) => (value.Type, required) switch
    {
        (WasmFunctionType, WasmFunctionType) => ((WasmFunction)value).DefinedType.IsSubtypeOf(function!),
        (WasmTableType actual, WasmTableType wanted) => actual.ElementType == wanted.ElementType
            && actual.Is64 == wanted.Is64
            && LimitsMatch(actual.Minimum, actual.Maximum, wanted.Minimum, wanted.Maximum),
        (WasmMemoryType actual, WasmMemoryType wanted) => actual.Is64 == wanted.Is64 && actual.Shared == wanted.Shared &&
            LimitsMatch(actual.Minimum, actual.Maximum, wanted.Minimum, wanted.Maximum),
        (WasmGlobalType actual, WasmGlobalType wanted) => actual.Mutable == wanted.Mutable
            && (wanted.Mutable ? actual.ValueType == wanted.ValueType : actual.ValueType.Matches(wanted.ValueType)),
        (WasmTagType actual, WasmTagType) => actual.Defined == function,
        _ => false,
    };

    private static bool LimitsMatch(ulong minimum, ulong? maximum, ulong wantedMinimum, ulong? wantedMaximum) =>
        minimum >= wantedMinimum && (wantedMaximum is null || (maximum is not null && maximum <= wantedMaximum));

    // No memory or table reaches 2^32, so a larger 64-bit offset is as far out of bounds as the largest 32-bit one.
    private static uint SegmentOffset(WasmInstance instance, ByteRange expression, bool wide, CodeWalker walker) => wide
        ? (uint)Math.Min(
            (ulong)ConstantEvaluator.Evaluate(instance, expression, WasmValueType.I64, walker).AsInt64(), uint.MaxValue)
        : (uint)ConstantEvaluator.Evaluate(instance, expression, WasmValueType.I32, walker).AsInt32();

    // Segments are applied in order, and what an earlier one wrote stays if a later one traps.
    private static void InitializeTables(WasmInstance instance, CodeWalker walker)
    {
        ElementSegments segments = instance.Module.Data.Elements;

        // What the second pass needs, so that it does not read every entry again.
        var targets = new (SegmentMode Mode, int Table, ByteRange Offset)[segments.Length];
        for (int i = 0; i < segments.Length; i++)
        {
            // Reading a segment's entries takes as long as the module made them, so it can be stopped.
            ElementSegment segment = segments.Read(i, walker);
            targets[i] = (segment.Mode, segment.Table, segment.Offset);
            object?[] references;
            instance.Store.Count(1 + Work.ForElements(segment.Functions?.Length ?? 0));
            if (segment.Functions is { } functions)
            {
                references = new object?[functions.Length];
                for (int k = 0; k < functions.Length; k++)
                {
                    references[k] = instance.Functions[functions[k]];
                }
            }
            else
            {
                ByteRange[] expressions = segment.Expressions!;
                references = new object?[expressions.Length];
                for (int k = 0; k < expressions.Length; k++)
                {
                    references[k] = ConstantEvaluator.Evaluate(instance, expressions[k], segment.Type, walker).Reference;
                }
            }

            instance.ElementSegments[i] = references;
        }

        for (int i = 0; i < targets.Length; i++)
        {
            (SegmentMode Mode, int Table, ByteRange Offset) segment = targets[i];
            if (segment.Mode == SegmentMode.Active)
            {
                uint offset = SegmentOffset(instance, segment.Offset, instance.Module.Data.Tables[segment.Table].Is64, walker);
                Span<object?> table = instance.Tables[segment.Table].Elements;
                object?[] references = instance.ElementSegments[i];
                if (offset + (ulong)references.Length > (ulong)table.Length)
                {
                    Traps.Throw(WasmTrapKind.TableOutOfBounds);
                }

                references.CopyTo(table[(int)offset..]);
            }

            if (segment.Mode != SegmentMode.Passive)
            {
                instance.ElementSegments[i] = [];
            }
        }
    }

    private static void InitializeMemory(WasmInstance instance, CodeWalker walker)
    {
        ModuleData data = instance.Module.Data;
        for (int i = 0; i < data.Data.Length; i++)
        {
            DataSegment segment = data.Data[i];
            if (segment.Mode != SegmentMode.Active)
            {
                continue;
            }

            uint offset = SegmentOffset(instance, segment.Offset, data.Memories[segment.Memory].Is64, walker);
            Span<byte> memory = instance.Memories[segment.Memory].Span;
            if (offset + (ulong)segment.Bytes.Length > (ulong)memory.Length)
            {
                Traps.Throw(WasmTrapKind.MemoryOutOfBounds);
            }

            data.Bytes.AsSpan(segment.Bytes.Offset, segment.Bytes.Length).CopyTo(memory[(int)offset..]);
            instance.DroppedData[i] = true;
        }
    }
}

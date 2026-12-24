using System.Collections.Immutable;
using RecursiveAI.OneWasm.Validation;

namespace RecursiveAI.OneWasm.Binary;

/// <summary>
/// Reads the sections of a binary module and checks everything outside function bodies (specification section
/// "Modules", in both "Binary Format" and "Validation").
/// </summary>
internal static class ModuleParser
{
    private const uint Magic = 0x6D736100;
    private const uint MaxPages = 65536;

    /// <summary>Reads the sections of a module that may use everything.</summary>
    public static ModuleData Parse(byte[] bytes, WasmLimits limits, CancellationToken cancellationToken) =>
        Parse(bytes, limits, WasmFeatures.All, cancellationToken);

    /// <summary>Reads <paramref name="bytes"/>, which the result keeps.</summary>
    public static ModuleData Parse(byte[] bytes, WasmLimits limits, WasmFeatures features, CancellationToken cancellationToken)
    {
        var reader = new Reader(bytes, 0, bytes.Length);
        if (reader.Remaining < 4 || reader.Fixed32() != Magic)
        {
            throw Reader.Error("magic header not detected", 0);
        }

        if (reader.Fixed32() != 1)
        {
            throw Reader.Error("unknown binary version", 4);
        }

        var module = new ModuleData { Bytes = bytes, Limits = limits, Features = features };
        var custom = new List<CustomEntry>();
        int lastOrder = 0;
        int declaredFunctions = 0;
        bool sawCode = false;
        bool sawData = false;
        while (!reader.AtEnd)
        {
            cancellationToken.ThrowIfCancellationRequested();
            byte id = reader.Byte();
            ByteRange range = reader.Range(reader.U32());
            var section = new Reader(bytes, range.Offset, range.Offset + range.Length);
            if (id == 0)
            {
                string name = section.Name();
                custom.Add(new CustomEntry(name, new ByteRange(section.Position, section.Remaining)));
                continue;
            }

            // Sections appear once, in id order, except that tags (13) come before globals (6) and the data
            // count (12) before code (10).
            int order = id switch
            {
                <= 5 => id,
                13 => 6,
                <= 9 => id + 1,
                12 => 11,
                10 => 12,
                11 => 13,
                _ => throw Reader.Error("malformed section id", range.Offset),
            };
            if (order <= lastOrder)
            {
                throw Reader.Error("unexpected content after last section", range.Offset);
            }

            lastOrder = order;
            switch (id)
            {
                case 1:
                    ReadTypes(ref section, module);
                    break;
                case 2:
                    ReadImports(ref section, module);
                    break;
                case 3:
                    declaredFunctions = ReadFunctions(ref section, module);
                    break;
                case 4:
                    ReadTables(ref section, module);
                    break;
                case 5:
                    ReadMemories(ref section, module);
                    break;
                case 13:
                    ReadTags(ref section, module);
                    break;
                case 6:
                    ReadGlobals(ref section, module);
                    break;
                case 7:
                    ReadExports(ref section, module);
                    break;
                case 8:
                    ReadStart(ref section, module);
                    break;
                case 9:
                    ReadElements(ref section, module);
                    break;
                case 10:
                    sawCode = true;
                    ReadCode(ref section, module, declaredFunctions);
                    break;
                case 11:
                    sawData = true;
                    ReadData(ref section, module);
                    break;
                default:
                    // Each segment takes at least two bytes, so the count is checked against the whole module.
                    uint count = section.U32();
                    if (count > (uint)bytes.Length)
                    {
                        throw section.Error("data count and data section have inconsistent lengths");
                    }

                    module.DataCount = (int)count;
                    break;
            }

            if (!section.AtEnd)
            {
                throw section.Error("section size mismatch");
            }
        }

        if (!sawCode && declaredFunctions != 0)
        {
            throw reader.Error("function and code section have inconsistent lengths");
        }

        if (module.DataCount >= 0 && !sawData && module.DataCount != 0)
        {
            throw reader.Error("data count and data section have inconsistent lengths");
        }

        module.CustomSections = [.. custom];
        return module;
    }

    private static void ReadTypes(ref Reader section, ModuleData module)
    {
        var types = new WasmFunctionType[section.Count(3)];
        for (int i = 0; i < types.Length; i++)
        {
            if (section.Byte() != 0x60)
            {
                throw section.Error("malformed function type");
            }

            ImmutableArray<WasmValueType> parameters = ReadResultType(ref section, module.Limits);
            ImmutableArray<WasmValueType> results = ReadResultType(ref section, module.Limits);
            types[i] = new WasmFunctionType(parameters.AsSpan(), results.AsSpan());
        }

        module.Types = types;
    }

    private static ImmutableArray<WasmValueType> ReadResultType(ref Reader section, WasmLimits limits)
    {
        int count = section.Count();
        if (count > limits.MaxParameters)
        {
            throw new WasmLimitException(WasmLimitKind.Parameters, $"A function type has more than {limits.MaxParameters} values.");
        }

        var builder = ImmutableArray.CreateBuilder<WasmValueType>(count);
        for (int i = 0; i < count; i++)
        {
            builder.Add(section.ValueType());
        }

        return builder.MoveToImmutable();
    }

    private static int ReadTypeIndex(ref Reader section, ModuleData module)
    {
        uint index = section.U32();
        return index < (uint)module.Types.Length ? (int)index : throw section.Error("unknown type");
    }

    private static void CheckFunctionCount(long count, WasmLimits limits)
    {
        if (count > limits.MaxFunctions)
        {
            throw new WasmLimitException(WasmLimitKind.Functions, $"The module has more than {limits.MaxFunctions} functions.");
        }
    }

    private static void ReadImports(ref Reader section, ModuleData module)
    {
        var imports = new ImportEntry[section.Count(4)];
        var functions = new List<int>();
        var tables = new List<WasmTableType>();
        var memories = new List<WasmMemoryType>();
        var globals = new List<GlobalEntry>();
        var tags = new List<int>();
        for (int i = 0; i < imports.Length; i++)
        {
            string from = section.Name();
            string name = section.Name();
            WasmExternType type;
            switch (section.Byte())
            {
                case 0:
                    int index = ReadTypeIndex(ref section, module);
                    CheckFunctionCount(functions.Count + 1L, module.Limits);
                    functions.Add(index);
                    type = module.Types[index];
                    break;
                case 1:
                    WasmTableType table = ReadTableType(ref section);
                    tables.Add(table);
                    type = table;
                    break;
                case 2:
                    WasmMemoryType memory = ReadMemoryType(ref section, module);
                    memories.Add(memory);
                    type = memory;
                    break;
                case 3:
                    WasmGlobalType global = ReadGlobalType(ref section);
                    globals.Add(new GlobalEntry(global, default));
                    type = global;
                    break;
                case 4:
                    int tag = ReadTag(ref section, module);
                    tags.Add(tag);
                    type = module.TagType(tag);
                    break;
                default:
                    throw section.Error("malformed import kind");
            }

            imports[i] = new ImportEntry(from, name, type);
        }

        CheckMemoryCount(memories.Count, ref section);
        module.Imports = imports;
        module.FunctionTypes = [.. functions];
        module.ImportedFunctionCount = functions.Count;
        module.Tables = [.. tables];
        module.ImportedTableCount = tables.Count;
        module.Memories = [.. memories];
        module.ImportedMemoryCount = memories.Count;
        module.Globals = [.. globals];
        module.ImportedGlobalCount = globals.Count;
        module.Tags = [.. tags];
        module.ImportedTagCount = tags.Count;
    }

    private static int ReadTag(ref Reader section, ModuleData module)
    {
        if (section.Byte() != 0)
        {
            throw section.Error("malformed tag attribute");
        }

        int index = ReadTypeIndex(ref section, module);
        return module.Types[index].Results.Length == 0 ? index : throw section.Error("non-empty tag result type");
    }

    private static void ReadTags(ref Reader section, ModuleData module)
    {
        int count = section.Count(2);
        int[] tags = new int[module.Tags.Length + count];
        module.Tags.CopyTo(tags, 0);
        for (int i = module.ImportedTagCount; i < tags.Length; i++)
        {
            tags[i] = ReadTag(ref section, module);
        }

        module.Tags = tags;
    }

    private static int ReadFunctions(ref Reader section, ModuleData module)
    {
        int count = section.Count();
        int imported = module.ImportedFunctionCount;
        CheckFunctionCount((long)imported + count, module.Limits);
        int[] types = new int[imported + count];
        module.FunctionTypes.CopyTo(types, 0);
        for (int i = imported; i < types.Length; i++)
        {
            types[i] = ReadTypeIndex(ref section, module);
        }

        module.FunctionTypes = types;
        return count;
    }

    // Bit 0 of the flags: there is a maximum; bit 1, for memories only: shared (threads proposal, "Spec Changes").
    private static (ulong Minimum, ulong? Maximum, bool Shared) ReadLimits(ref Reader section, bool allowShared = false)
    {
        byte flags = section.Byte();
        if (flags > (allowShared ? 3 : 1))
        {
            throw section.Error("malformed limits flags");
        }

        uint minimum = section.U32();
        uint? maximum = (flags & 1) != 0 ? section.U32() : null;
        return minimum > maximum ? throw section.Error("size minimum must not be greater than maximum") : (minimum, maximum, flags >= 2);
    }

    private static WasmTableType ReadTableType(ref Reader section)
    {
        WasmValueType element = section.ReferenceType();
        (ulong minimum, ulong? maximum, _) = ReadLimits(ref section);
        return new WasmTableType(element, minimum, maximum);
    }

    private static WasmMemoryType ReadMemoryType(ref Reader section, ModuleData module)
    {
        (ulong minimum, ulong? maximum, bool shared) = ReadLimits(ref section, allowShared: (module.Features & WasmFeatures.Threads) != 0);
        if (minimum > MaxPages || maximum > MaxPages)
        {
            throw section.Error("memory size must be at most 65536 pages (4GiB)");
        }

        return shared && maximum is null
            ? throw section.Error("shared memory must have maximum")
            : new WasmMemoryType(minimum, maximum) { Shared = shared };
    }

    private static WasmGlobalType ReadGlobalType(ref Reader section)
    {
        WasmValueType type = section.ValueType();
        byte mutability = section.Byte();
        return mutability <= 1 ? new WasmGlobalType(type, mutability == 1) : throw section.Error("malformed mutability");
    }

    private static void CheckMemoryCount(long count, ref Reader section)
    {
        if (count > 1)
        {
            throw section.Error("multiple memories");
        }
    }

    private static void ReadTables(ref Reader section, ModuleData module)
    {
        int count = section.Count(3);
        var tables = new WasmTableType[module.Tables.Length + count];
        module.Tables.CopyTo(tables, 0);
        for (int i = module.ImportedTableCount; i < tables.Length; i++)
        {
            tables[i] = ReadTableType(ref section);
        }

        module.Tables = tables;
    }

    private static void ReadMemories(ref Reader section, ModuleData module)
    {
        int count = section.Count(2);
        CheckMemoryCount((long)module.Memories.Length + count, ref section);
        if (count == 1)
        {
            module.Memories = [ReadMemoryType(ref section, module)];
        }
    }

    private static void ReadGlobals(ref Reader section, ModuleData module)
    {
        int count = section.Count(4);
        var globals = new GlobalEntry[module.Globals.Length + count];
        module.Globals.CopyTo(globals, 0);
        module.Globals = globals;
        for (int i = module.ImportedGlobalCount; i < globals.Length; i++)
        {
            WasmGlobalType type = ReadGlobalType(ref section);
            globals[i] = new GlobalEntry(type, ReadConstant(ref section, module, type.ValueType));
        }
    }

    private static void ReadExports(ref Reader section, ModuleData module)
    {
        var exports = new ExportEntry[section.Count(3)];
        var names = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < exports.Length; i++)
        {
            string name = section.Name();
            byte kind = section.Byte();
            uint index = section.U32();
            (int count, string unknown) = kind switch
            {
                0 => (module.FunctionTypes.Length, "unknown function"),
                1 => (module.Tables.Length, "unknown table"),
                2 => (module.Memories.Length, "unknown memory"),
                3 => (module.Globals.Length, "unknown global"),
                4 => (module.Tags.Length, "unknown tag"),
                _ => throw section.Error("malformed export kind"),
            };
            if (index >= (uint)count)
            {
                throw section.Error(unknown);
            }

            if (!names.Add(name))
            {
                throw section.Error("duplicate export name");
            }

            if (kind == 0)
            {
                module.DeclareFunction((int)index);
            }

            exports[i] = new ExportEntry(name, (WasmExternalKind)kind, (int)index);
        }

        module.Exports = exports;
    }

    private static void ReadStart(ref Reader section, ModuleData module)
    {
        uint index = section.U32();
        if (index >= (uint)module.FunctionTypes.Length)
        {
            throw section.Error("unknown function");
        }

        WasmFunctionType type = module.Types[module.FunctionTypes[index]];
        if (type.Parameters.Length != 0 || type.Results.Length != 0)
        {
            throw section.Error("start function");
        }

        module.StartFunction = (int)index;
    }

    private static void ReadElements(ref Reader section, ModuleData module)
    {
        var segments = new ElementSegment[section.Count(3)];
        for (int i = 0; i < segments.Length; i++)
        {
            // Bit 0: passive or declarative. Bit 1: an explicit table, or declarative. Bit 2: expressions.
            uint flags = section.U32();
            if (flags > 7)
            {
                throw section.Error("malformed elements segment kind");
            }

            SegmentMode mode = (flags & 1) == 0 ? SegmentMode.Active
                : (flags & 2) == 0 ? SegmentMode.Passive : SegmentMode.Declarative;
            bool expressions = (flags & 4) != 0;
            uint table = 0;
            ByteRange offset = default;
            if (mode == SegmentMode.Active)
            {
                if ((flags & 2) != 0)
                {
                    table = section.U32();
                }

                if (table >= (uint)module.Tables.Length)
                {
                    throw section.Error("unknown table");
                }

                offset = ReadConstant(ref section, module, WasmValueType.I32);
            }

            WasmValueType type = WasmValueType.FuncRef;
            if ((flags & 3) != 0)
            {
                if (expressions)
                {
                    type = section.ReferenceType();
                }
                else if (section.Byte() != 0)
                {
                    throw section.Error("malformed element kind");
                }
            }

            if (mode == SegmentMode.Active && module.Tables[table].ElementType != type)
            {
                throw section.Error("type mismatch");
            }

            int[]? functions = null;
            ByteRange[]? values = null;
            if (expressions)
            {
                values = new ByteRange[section.Count(2)];
                for (int j = 0; j < values.Length; j++)
                {
                    values[j] = ReadConstant(ref section, module, type);
                }
            }
            else
            {
                functions = new int[section.Count()];
                for (int j = 0; j < functions.Length; j++)
                {
                    uint index = section.U32();
                    if (index >= (uint)module.FunctionTypes.Length)
                    {
                        throw section.Error("unknown function");
                    }

                    functions[j] = (int)index;
                    module.DeclareFunction((int)index);
                }
            }

            segments[i] = new ElementSegment(mode, type, (int)table, offset, functions, values);
        }

        module.Elements = segments;
    }

    private static void ReadCode(ref Reader section, ModuleData module, int declared)
    {
        int count = section.Count();
        if (count != declared)
        {
            throw section.Error("function and code section have inconsistent lengths");
        }

        var bodies = new ByteRange[count];
        for (int i = 0; i < count; i++)
        {
            bodies[i] = section.Range(section.U32());
        }

        module.Bodies = bodies;
    }

    private static void ReadData(ref Reader section, ModuleData module)
    {
        int count = section.Count(2);
        if (module.DataCount >= 0 && count != module.DataCount)
        {
            throw section.Error("data count and data section have inconsistent lengths");
        }

        var segments = new DataSegment[count];
        for (int i = 0; i < count; i++)
        {
            uint flags = section.U32();
            if (flags > 2)
            {
                throw section.Error("malformed data segment kind");
            }

            SegmentMode mode = flags == 1 ? SegmentMode.Passive : SegmentMode.Active;
            uint memory = flags == 2 ? section.U32() : 0;
            ByteRange offset = default;
            if (mode == SegmentMode.Active)
            {
                if (memory >= (uint)module.Memories.Length)
                {
                    throw section.Error("unknown memory");
                }

                offset = ReadConstant(ref section, module, WasmValueType.I32);
            }

            segments[i] = new DataSegment(mode, (int)memory, offset, section.Range(section.U32()));
        }

        module.Data = segments;
    }

    private static ByteRange ReadConstant(ref Reader section, ModuleData module, WasmValueType type)
    {
        var sink = new DeclareSink(module);
        int start = section.Position;
        section.Position = BodyDecoder.ReadConstant(module, start, section.End, type, ref sink);
        return new ByteRange(start, section.Position - start);
    }

    // A function named outside the bodies may be taken by ref.func inside them.
    private readonly struct DeclareSink(ModuleData module) : IBodySink
    {
        public void Instruction(in InstructionInfo instruction)
        {
            if (instruction.Opcode == Opcode.RefFunc)
            {
                module.DeclareFunction(instruction.Index);
            }
        }

        public void BeginBody(in BodyInfo body)
        {
        }

        public void Block(in BlockInfo block)
        {
        }

        public void Loop(in BlockInfo block)
        {
        }

        public void If(in BlockInfo block)
        {
        }

        public void Else(in BlockInfo block)
        {
        }

        public void End(in BlockInfo block)
        {
        }

        public void Branch(in BranchInfo branch)
        {
        }

        public void BranchIf(int conditionSlot, in BranchInfo branch)
        {
        }

        public void BranchTable(int selectorSlot, int targetCount)
        {
        }

        public void BranchTableTarget(int index, in BranchInfo branch)
        {
        }

        public void EndBody(int frameSlots)
        {
        }

        public void Try(in BlockInfo block)
        {
        }

        public void CatchClause(in CatchInfo clause)
        {
        }

        public void TryTable(in BlockInfo block)
        {
        }

        public void Catch(in BlockInfo block, int tagIndex, ReadOnlySpan<WasmValueType> values)
        {
        }

        public void Delegate(in BlockInfo block, int targetDepth)
        {
        }
    }
}

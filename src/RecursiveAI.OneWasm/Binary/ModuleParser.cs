using System.Runtime.InteropServices;
using RecursiveAI.OneWasm.Types;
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

    /// <summary>
    /// Reads <paramref name="bytes"/>, which the result keeps. <paramref name="poll"/> is called every so often
    /// while the sections are read and may throw to stop.
    /// </summary>
    public static ModuleData Parse(
        byte[] bytes, WasmLimits limits, WasmFeatures features, CancellationToken cancellationToken, Action? poll = null)
    {
        var reader = new Reader(bytes, 0, bytes.Length);
        ReadHeader(ref reader);
        var sections = new Sections(
            new ModuleData { Bytes = bytes, Limits = limits, Features = features }, poll, cancellationToken);
        while (!reader.AtEnd)
        {
            cancellationToken.ThrowIfCancellationRequested();
            byte id = reader.Byte();
            sections.Read(id, reader.Range(reader.U32()), bytes.Length);
        }

        return sections.Finish(bytes.Length);
    }

    public static void ReadHeader(ref Reader reader)
    {
        if (reader.Remaining < 4 || reader.Fixed32() != Magic)
        {
            throw Reader.Error("magic header not detected", 0);
        }

        if (reader.Fixed32() != 1)
        {
            throw Reader.Error("unknown binary version", 4);
        }
    }

    /// <summary>
    /// What the sections read so far have said. Each one needs only itself and those before it, so a module can
    /// be read while its bytes still arrive.
    /// </summary>
    internal sealed class Sections
    {
        private readonly ModuleData module;
        private readonly List<CustomEntry> _custom = [];
        private int _lastOrder;
        private int _declaredFunctions;
        private bool _sawCode;
        private bool _sawData;

        public Sections(ModuleData module, Action? poll, CancellationToken cancellationToken)
        {
            this.module = module;
            var constants = new CodeWalker(module);
            constants.StopWith(poll, cancellationToken);
            module.ConstantWalker = constants;
        }

        public ModuleData Module => module;

        // Sections appear once, in id order, except that tags (13) come before globals (6) and the data
        // count (12) before code (10).
        public void Enter(byte id, int offset)
        {
            int order = id switch
            {
                <= 5 => id,
                13 => 6,
                <= 9 => id + 1,
                12 => 11,
                10 => 12,
                11 => 13,
                _ => throw Reader.Error("malformed section id", offset),
            };
            if (order <= _lastOrder)
            {
                throw Reader.Error("unexpected content after last section", offset);
            }

            _lastOrder = order;
        }

        /// <summary>The code section's count, and room for that many bodies.</summary>
        public ByteRange[] ReadBodyCount(ref Reader section)
        {
            _sawCode = true;
            int count = section.Count();
            return count == _declaredFunctions
                ? new ByteRange[count]
                : throw section.Error("function and code section have inconsistent lengths");
        }

        /// <summary>Reads one whole section; <paramref name="moduleLength"/> is the most the module can be.</summary>
        public void Read(byte id, ByteRange range, int moduleLength)
        {
            // There can be tens of millions of custom sections.
            Count(module);
            var section = new Reader(module.Bytes, range.Offset, range.Offset + range.Length) { Features = module.Features };
            if (id == 0)
            {
                Bounded(_custom.Count + 1L, WasmLimits.MaxCustomSections, "custom sections");
                string name = section.Name();
                _custom.Add(new CustomEntry(name, new ByteRange(section.Position, section.Remaining)));
                return;
            }

            Enter(id, range.Offset);
            switch (id)
            {
                case 1:
                    ReadTypes(ref section, module);
                    break;
                case 2:
                    ReadImports(ref section, module);
                    break;
                case 3:
                    _declaredFunctions = ReadFunctions(ref section, module);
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
                    ReadCode(ref section, ReadBodyCount(ref section), module);
                    break;
                case 11:
                    _sawData = true;
                    ReadData(ref section, module);
                    break;
                default:
                    // Each segment takes at least two bytes, so the count is checked against the whole module.
                    uint count = section.U32();
                    if (count > (uint)moduleLength)
                    {
                        throw section.Error("data count and data section have inconsistent lengths");
                    }

                    module.DataCount = Bounded(count, WasmLimits.MaxDataSegments, "data segments");
                    break;
            }

            if (!section.AtEnd)
            {
                throw section.Error("section size mismatch");
            }
        }

        /// <summary>The checks that need the end of the module.</summary>
        public ModuleData Finish(int length)
        {
            if (!_sawCode && _declaredFunctions != 0)
            {
                throw Reader.Error("function and code section have inconsistent lengths", length);
            }

            if (module.DataCount >= 0 && !_sawData && module.DataCount != 0)
            {
                throw Reader.Error("data count and data section have inconsistent lengths", length);
            }

            module.CustomSections = [.. _custom];
            module.ConstantWalker = null;
            return module;
        }
    }

    // One more item of a section, so that reading any number of them can be stopped. Counted and not timed: the
    // same module is polled at the same places.
    private static void Count(ModuleData module, long steps = CodeWalker.ItemSteps) => module.ConstantWalker!.Count(steps);

    // Refuses a count over its limit before anything is made for it.
    private static int Bounded(long count, int limit, string what) => count <= limit
        ? (int)count
        : throw new WasmLimitException(WasmLimitKind.Definitions, $"The module has more than {limit} {what}.");

    public static void CheckBodySize(uint size)
    {
        if (size > WasmLimits.MaxFunctionBodySize)
        {
            throw new WasmLimitException(
                WasmLimitKind.Definitions, $"A function body is longer than {WasmLimits.MaxFunctionBodySize} bytes.");
        }
    }

    private static void ReadTypes(ref Reader section, ModuleData module)
    {
        var types = new List<TypeDefinition>();
        for (int groups = Bounded(section.Count(2), WasmLimits.MaxRecursionGroups, "recursion groups"); groups > 0; groups--)
        {
            int offset = section.Position;
            int count = 1;
            bool collected = (module.Features & WasmFeatures.Gc) != 0;
            if (collected && section.Peek() == 0x4E)
            {
                section.Position++;
                count = section.Count(2);
            }

            if ((long)types.Count + count > WasmLimits.MaxTypes)
            {
                throw new WasmLimitException(WasmLimitKind.Types, $"The module has more than {WasmLimits.MaxTypes} types.");
            }

            var group = new RawType[count];
            for (int i = 0; i < count; i++)
            {
                group[i] = ReadType(ref section, module.Limits, types.Count, types.Count + count);
                Count(module, TypeDefinition.Steps(group[i]));
            }

            types.AddRange(TypeDefinition.Intern(
                group, types.Count, CollectionsMarshal.AsSpan(types), offset, module.ConstantWalker));
        }

        module.Types = [.. types];
    }

    // One "sub type"; the types it may name are those before the end of its recursion group.
    private static RawType ReadType(ref Reader section, WasmLimits limits, int first, int typeCount)
    {
        bool final = true;
        int super = -1;
        byte form = section.Byte();
        bool collected = (section.Features & WasmFeatures.Gc) != 0;
        if (collected && form is 0x4F or 0x50)
        {
            final = form == 0x4F;
            int supers = section.Count();
            if (supers > 1)
            {
                throw section.Error("sub type has more than one supertype");
            }

            if (supers == 1)
            {
                uint index = section.U32();
                super = index < (uint)typeCount ? (int)index : throw section.Error("unknown type");
            }

            form = section.Byte();
        }

        switch (form)
        {
            case 0x60:
                RawValue[] parameters = ReadResultType(ref section, limits, typeCount);
                RawValue[] results = ReadResultType(ref section, limits, typeCount);
                return new RawType(CompositeKind.Function, final, super, parameters, results, []);
            case 0x5F when collected:
                int count = section.Count(2);
                if (count > WasmLimits.MaxFields)
                {
                    throw new WasmLimitException(WasmLimitKind.Types, $"A structure has more than {WasmLimits.MaxFields} fields.");
                }

                var fields = new RawValue[count];
                for (int i = 0; i < count; i++)
                {
                    fields[i] = ReadFieldType(ref section, typeCount);
                }

                return new RawType(CompositeKind.Struct, final, super, [], [], fields);
            case 0x5E when collected:
                return new RawType(CompositeKind.Array, final, super, [], [], [ReadFieldType(ref section, typeCount)]);
            default:
                throw section.Error("malformed function type");
        }
    }

    private static RawValue ReadFieldType(ref Reader section, int typeCount)
    {
        RawValue field;
        if (section.Peek() is 0x78 or 0x77)
        {
            field = new RawValue(WasmValueType.I32, -1, section.Byte() == 0x78 ? 1 : 2);
        }
        else
        {
            field = section.RawValueType(typeCount);
            WasmValueType type = field.Type;
            int size = type.IsReference ? 0
                : type == WasmValueType.V128 ? 16
                : type == WasmValueType.I64 || type == WasmValueType.F64 ? 8 : 4;
            field = field with { Size = size };
        }

        byte mutability = section.Byte();
        return mutability <= 1 ? field with { Mutable = mutability == 1 } : throw section.Error("malformed mutability");
    }

    private static RawValue[] ReadResultType(ref Reader section, WasmLimits limits, int typeCount)
    {
        int count = section.Count();
        if (count > limits.MaxParameters)
        {
            throw new WasmLimitException(WasmLimitKind.Parameters, $"A function type has more than {limits.MaxParameters} values.");
        }

        var types = new RawValue[count];
        for (int i = 0; i < count; i++)
        {
            types[i] = section.RawValueType(typeCount);
        }

        return types;
    }

    private static int ReadTypeIndex(ref Reader section, ModuleData module)
    {
        uint index = section.U32();
        return index >= (uint)module.Types.Length ? throw section.Error("unknown type")
            : module.Types[index].Kind != CompositeKind.Function ? throw section.Error("type mismatch: not a function type")
            : (int)index;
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
        var imports = new ImportEntry[Bounded(section.Count(4), WasmLimits.MaxImports, "imports")];
        var functions = new List<int>();
        var tables = new List<WasmTableType>();
        var memories = new List<WasmMemoryType>();
        var globals = new List<GlobalEntry>();
        var tags = new List<int>();
        for (int i = 0; i < imports.Length; i++)
        {
            Count(module);
            string from = section.Name();
            string name = section.Name();
            WasmExternType type;
            switch (section.Byte())
            {
                case 0:
                    int index = ReadTypeIndex(ref section, module);
                    CheckFunctionCount(functions.Count + 1L, module.Limits);
                    functions.Add(index);
                    type = module.Types[index].Function!;
                    break;
                case 1:
                    Bounded(tables.Count + 1, WasmLimits.MaxTables, "tables");
                    WasmTableType table = ReadTableType(ref section, module);
                    tables.Add(table);
                    type = table;
                    break;
                case 2:
                    WasmMemoryType memory = ReadMemoryType(ref section, module);
                    memories.Add(memory);
                    type = memory;
                    break;
                case 3:
                    WasmGlobalType global = ReadGlobalType(ref section, module);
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

        CheckMemoryCount(memories.Count);
        module.Imports = imports;
        module.FunctionTypes = [.. functions];
        module.ImportedFunctionCount = functions.Count;
        module.Tables = [.. tables];
        module.TableInitializers = new ByteRange[tables.Count];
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
        return module.Types[index].Function!.Results.Length == 0 ? index : throw section.Error("non-empty tag result type");
    }

    private static void ReadTags(ref Reader section, ModuleData module)
    {
        int count = Bounded(section.Count(2), WasmLimits.MaxTags, "tags");
        int[] tags = new int[module.Tags.Length + count];
        module.Tags.CopyTo(tags, 0);
        for (int i = module.ImportedTagCount; i < tags.Length; i++)
        {
            Count(module);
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
            Count(module);
            types[i] = ReadTypeIndex(ref section, module);
        }

        module.FunctionTypes = types;
        return count;
    }

    // Bit 0 of the flags: a maximum follows. Bit 1, for memories only: shared (threads proposal, "Spec Changes").
    // Bit 2: the address type is i64 (specification section "Limits").
    private static (ulong Minimum, ulong? Maximum, bool Is64, bool Shared) ReadLimits(ref Reader section, bool allowShared = false)
    {
        byte flags = section.Byte();
        if ((flags & ~(allowShared ? 7 : 5)) != 0)
        {
            throw section.Error("malformed limits flags");
        }

        ulong minimum = section.U64();
        ulong? maximum = (flags & 1) != 0 ? section.U64() : null;
        return (minimum, maximum, (flags & 4) != 0, (flags & 2) != 0);
    }

    private static WasmTableType ReadTableType(ref Reader section, ModuleData module)
    {
        WasmValueType element = section.ReferenceType(module.Types);
        (ulong minimum, ulong? maximum, bool wide, _) = ReadLimits(ref section);
        if (!wide && (minimum > uint.MaxValue || maximum > uint.MaxValue))
        {
            throw section.Error("table size must be at most 2^32-1");
        }

        return minimum > maximum
            ? throw section.Error("size minimum must not be greater than maximum")
            : new WasmTableType(element, minimum, maximum) { Is64 = wide };
    }

    private static WasmMemoryType ReadMemoryType(ref Reader section, ModuleData module)
    {
        (ulong minimum, ulong? maximum, bool wide, bool shared) = ReadLimits(
            ref section, allowShared: (module.Features & WasmFeatures.Threads) != 0);
        ulong most = wide ? 1UL << 48 : MaxPages;
        if (minimum > most || maximum > most)
        {
            throw section.Error(wide
                ? "memory size must be at most 2^48 pages (16EiB)" : "memory size must be at most 65536 pages (4GiB)");
        }

        if (minimum > maximum)
        {
            throw section.Error("size minimum must not be greater than maximum");
        }

        return shared && maximum is null
            ? throw section.Error("shared memory must have maximum")
            : new WasmMemoryType(minimum, maximum) { Is64 = wide, Shared = shared };
    }

    private static WasmGlobalType ReadGlobalType(ref Reader section, ModuleData module)
    {
        WasmValueType type = section.ValueType(module.Types);
        byte mutability = section.Byte();
        return mutability <= 1 ? new WasmGlobalType(type, mutability == 1) : throw section.Error("malformed mutability");
    }

    private static void CheckMemoryCount(long count)
    {
        if (count > WasmLimits.MaxMemories)
        {
            throw new WasmLimitException(WasmLimitKind.Memory, $"The module has more than {WasmLimits.MaxMemories} memories.");
        }
    }

    private static void ReadTables(ref Reader section, ModuleData module)
    {
        int count = section.Count(3);
        Bounded((long)module.Tables.Length + count, WasmLimits.MaxTables, "tables");
        var tables = new WasmTableType[module.Tables.Length + count];
        var initializers = new ByteRange[tables.Length];
        module.Tables.CopyTo(tables, 0);
        for (int i = module.ImportedTableCount; i < tables.Length; i++)
        {
            Count(module);
            // 0x40 0x00 says that an initial element follows the type.
            bool initialized = (module.Features & WasmFeatures.Gc) != 0 && section.Peek() == 0x40;
            if (initialized)
            {
                section.Position++;
                if (section.Byte() != 0)
                {
                    throw section.Error("zero byte expected");
                }
            }

            tables[i] = ReadTableType(ref section, module);
            if (initialized)
            {
                // Only imported globals exist this early.
                initializers[i] = ReadConstant(ref section, module, tables[i].ElementType, module.ImportedGlobalCount, module.ConstantWalker!);
            }
            else if (!tables[i].ElementType.IsNullable)
            {
                throw section.Error("type mismatch: the table needs an initial element");
            }
        }

        module.Tables = tables;
        module.TableInitializers = initializers;
    }

    private static void ReadMemories(ref Reader section, ModuleData module)
    {
        int count = section.Count(2);
        CheckMemoryCount((long)module.Memories.Length + count);
        var memories = new WasmMemoryType[module.Memories.Length + count];
        module.Memories.CopyTo(memories, 0);
        for (int i = module.ImportedMemoryCount; i < memories.Length; i++)
        {
            memories[i] = ReadMemoryType(ref section, module);
        }

        module.Memories = memories;
    }

    private static void ReadGlobals(ref Reader section, ModuleData module)
    {
        int count = section.Count(4);
        Bounded(count, WasmLimits.MaxGlobals, "globals");
        var globals = new GlobalEntry[module.Globals.Length + count];
        module.Globals.CopyTo(globals, 0);
        module.Globals = globals;
        for (int i = module.ImportedGlobalCount; i < globals.Length; i++)
        {
            Count(module);
            WasmGlobalType type = ReadGlobalType(ref section, module);

            // An initializer may read the globals before its own.
            globals[i] = new GlobalEntry(type, ReadConstant(ref section, module, type.ValueType, i, module.ConstantWalker!));
        }
    }

    private static void ReadExports(ref Reader section, ModuleData module)
    {
        var exports = new ExportEntry[Bounded(section.Count(3), WasmLimits.MaxExports, "exports")];
        var names = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < exports.Length; i++)
        {
            Count(module);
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

        WasmFunctionType type = module.Types[module.FunctionTypes[index]].Function!;
        if (type.Parameters.Length != 0 || type.Results.Length != 0)
        {
            throw section.Error("start function");
        }

        module.StartFunction = (int)index;
    }

    private static void ReadElements(ref Reader section, ModuleData module)
    {
        var segments = new ElementSegments(module, Bounded(section.Count(3), WasmLimits.MaxElementSegments, "element segments"));
        module.Elements = segments;
        for (int i = 0; i < segments.Length; i++)
        {
            Count(module);
            int start = section.Position;
            ElementSegment segment = ReadElement(ref section, module, module.ConstantWalker!);
            segments.Add(i, start, in segment);
        }
    }

    // Decodes again a segment that was read and checked with the module.
    public static ElementSegment ReadElement(ModuleData module, int start, CodeWalker walker)
    {
        var reader = new Reader(module.Bytes, start, module.Bytes.Length) { Features = module.Features };
        return ReadElement(ref reader, module, walker);
    }

    private static ElementSegment ReadElement(ref Reader section, ModuleData module, CodeWalker walker)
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

            offset = ReadConstant(
                ref section, module, module.Tables[table].Is64 ? WasmValueType.I64 : WasmValueType.I32, module.Globals.Length,
                walker);
        }

        // Function indices make references that are never null; the short form with expressions is funcref.
        WasmValueType type = expressions ? WasmValueType.FuncRef : WasmValueType.FuncRef.AsNonNull();
        if ((flags & 3) != 0)
        {
            if (expressions)
            {
                type = section.ReferenceType(module.Types);
            }
            else if (section.Byte() != 0)
            {
                throw section.Error("malformed element kind");
            }
        }

        if (mode == SegmentMode.Active && !type.Matches(module.Tables[table].ElementType))
        {
            throw section.Error("type mismatch");
        }

        int[]? functions = null;
        ByteRange[]? values = null;
        if (expressions)
        {
            int entries = Bounded(section.Count(2), WasmLimits.MaxElementEntries, "entries in an element segment");
            values = entries == 0 ? [] : new ByteRange[entries];
            for (int j = 0; j < values.Length; j++)
            {
                values[j] = ReadConstant(ref section, module, type, module.Globals.Length, walker);
            }
        }
        else
        {
            int entries = Bounded(section.Count(), WasmLimits.MaxElementEntries, "entries in an element segment");
            functions = entries == 0 ? [] : new int[entries];
            for (int j = 0; j < functions.Length; j++)
            {
                walker.Count(1);
                uint index = section.U32();
                if (index >= (uint)module.FunctionTypes.Length)
                {
                    throw section.Error("unknown function");
                }

                functions[j] = (int)index;
                module.DeclareFunction((int)index);
            }
        }

        return new ElementSegment(mode, type, (int)table, offset, functions, values);
    }

    private static void ReadCode(ref Reader section, ByteRange[] bodies, ModuleData module)
    {
        for (int i = 0; i < bodies.Length; i++)
        {
            Count(module);
            uint size = section.U32();
            CheckBodySize(size);
            bodies[i] = section.Range(size);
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

        var segments = new DataSegment[Bounded(count, WasmLimits.MaxDataSegments, "data segments")];
        for (int i = 0; i < count; i++)
        {
            Count(module);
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

                offset = ReadConstant(
                    ref section, module, module.Memories[memory].Is64 ? WasmValueType.I64 : WasmValueType.I32, module.Globals.Length,
                    module.ConstantWalker!);
            }

            segments[i] = new DataSegment(mode, (int)memory, offset, section.Range(section.U32()));
        }

        module.Data = segments;
    }

    private static ByteRange ReadConstant(
        ref Reader section, ModuleData module, WasmValueType type, int globals, CodeWalker walker)
    {
        var sink = new DeclareSink(module);
        int start = section.Position;
        section.Position = BodyDecoder.ReadConstant(module, start, section.End, type, globals, ref sink, walker);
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

using System.Runtime.CompilerServices;
using RecursiveAI.OneWasm.Binary;
using RecursiveAI.OneWasm.Runtime;
using RecursiveAI.OneWasm.Types;

namespace RecursiveAI.OneWasm;

/// <content>Charging for what host functions of this library's packages make and do for a module.</content>
public sealed partial class WasmStore
{
    // The charge of each module the store keeps for its host. An entry goes when its module is collected, and
    // the charge is then given back.
    private readonly ConditionalWeakTable<WasmModule, Charge> _modules = [];

    // Charges what a compiled module holds, once however often it is handed to the store.
    internal void ChargeModule(WasmModule module)
    {
        if (_modules.TryGetValue(module, out _))
        {
            return;
        }

        var charge = new Charge(_account);
        // Not for a meter: whoever hands a module over has counted its bytes there already.
        charge.Grow(SizeOf(module.Data), metered: false);
        _modules.Add(module, charge);
    }

    // An estimate from above of the bytes and of what was built from them. The sizes per entry are those of the
    // objects and array elements in Binary/ModuleData.cs, rounded up.
    private static long SizeOf(ModuleData data)
    {
        long size = 1024 + data.Bytes.LongLength
            + (8L * data.Types.Length)
            + (16L * data.FunctionTypes.Length)
            + (48L * ((long)data.Globals.Length + data.Tables.Length + data.Memories.Length + data.Tags.Length))
            + (32L * data.Data.Length);

        // Equal types are one object.
        var seen = new HashSet<TypeDefinition>(ReferenceEqualityComparer.Instance);
        foreach (TypeDefinition type in data.Types)
        {
            if (seen.Add(type))
            {
                size += 160 + (16L * type.Fields.Length);
                if (type.Function is { } function)
                {
                    size += 16L * (function.Parameters.Length + function.Results.Length);
                }
            }
        }

        foreach (ImportEntry import in data.Imports)
        {
            size += 160 + (2L * (import.Module.Length + import.Name.Length));
        }

        foreach (ExportEntry export in data.Exports)
        {
            size += 96 + (2L * export.Name.Length);
        }

        foreach (ElementSegment element in data.Elements)
        {
            size += 96 + (4L * (element.Functions?.Length ?? 0)) + (8L * (element.Expressions?.Length ?? 0));
        }

        foreach (CustomEntry custom in data.CustomSections)
        {
            size += 96 + (2L * custom.Name.Length);
        }

        return size;
    }

    // Work in proportion to the bytes a host function is about to read or write.
    internal void ChargeHostWork(long bytes) => Count(Work.ForBytes(bytes));

    // Before an object is made that the module keeps references to; followed by TrackHostAllocation.
    internal void ChargeHostAllocation(long bytes)
    {
        Count(Work.ForBytes(bytes));
        _heap.Charge(bytes);
    }

    // The bytes stay charged while the object is reachable, estimated as for collected objects.
    internal void TrackHostAllocation(object made, long bytes) => _heap.Track(made, bytes);
}

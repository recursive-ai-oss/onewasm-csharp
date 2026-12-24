using RecursiveAI.OneWasm.Runtime;

namespace RecursiveAI.OneWasm;

/// <content>Charging for what host functions of this library's packages make and do for a module.</content>
public sealed partial class WasmStore
{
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

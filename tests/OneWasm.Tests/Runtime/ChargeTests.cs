using System.Runtime.CompilerServices;
using RecursiveAI.OneWasm.Text;

namespace RecursiveAI.OneWasm.Tests.Runtime;

public class ChargeTests
{
    private const int Limit = 1 << 20;

    private static readonly WasmModule Tiny = WasmModule.Compile(WasmText.ToBinary(
        """(module (global (export "g") i32 (i32.const 1)) (func (export "f") (result i32) global.get 0))"""));

    [Fact]
    public void KeptInstancesEndAtTheStoreLimit()
    {
        var store = new WasmStore(new WasmLimits { MaxStoreBytes = Limit });
        var kept = new List<object>();
        Assert.Equal(WasmLimitKind.Memory, Assert.Throws<WasmLimitException>(() =>
        {
            while (kept.Count < 100_000)
            {
                WasmInstance instance = store.Instantiate(Tiny);
                Assert.Equal(1, instance.Call("f").AsInt32());
                kept.Add(instance);
            }
        }).Kind);
        Assert.InRange(store.AllocatedBytes, Limit - 4096, Limit);
        GC.KeepAlive(kept);
    }

    [Fact]
    public void DroppedInstancesGiveTheirBytesBack()
    {
        var store = new WasmStore(new WasmLimits { MaxStoreBytes = Limit });
        for (int i = 0; i < 20_000; i++)
        {
            Use(store);
        }
    }

    [Fact]
    public void GlobalsAreCharged()
    {
        var store = new WasmStore(new WasmLimits { MaxStoreBytes = Limit });
        var kept = new List<object>();
        Assert.Throws<WasmLimitException>(() =>
        {
            while (kept.Count < 100_000)
            {
                kept.Add(store.CreateGlobal(new WasmGlobalType(WasmValueType.I32, false), 1));
            }
        });
        Assert.InRange(kept.Count, 1, Limit / 64);
        kept.Clear();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Use(WasmStore store) => store.Instantiate(Tiny).Call("f");
}

using RecursiveAI.OneWasm.Text;

namespace RecursiveAI.OneWasm.Tests.Runtime;

// Several memories, and memories and tables with 64-bit addresses.
public class AddressTests
{
    [Fact]
    public void EveryAccessUsesTheMemoryItNames()
    {
        WasmInstance instance = Wat.Load("""
            (module
              (memory $a (export "a") 1)
              (memory $b (export "b") 1 3)
              (data (memory $b) (i32.const 0) "xy")
              (func (export "run") (result i32) (local $n i32)
                (i32.store $b (i32.const 8) (i32.const 5))
                (i32.store8 $b (i32.const 12) (i32.const 6))
                (local.set $n (i32.load $b (i32.const 8)))
                (v128.store $b (i32.const 16) (v128.load $b (i32.const 0)))
                (v128.store32_lane $b offset=32 0 (i32.const 0) (v128.load8_lane $b 1 (i32.const 1) (v128.const i64x2 0 0)))
                (memory.copy $a $b (i32.const 0) (i32.const 16) (i32.const 2))
                (memory.fill $a (i32.const 2) (i32.const 7) (i32.const 1))
                (i32.add (local.get $n) (i32.load8_u (i32.const 2))))
              (func (export "grow") (result i32) (i32.add (memory.grow $b (i32.const 1)) (i32.mul (memory.size $b) (i32.const 10))))
              (func (export "size") (result i32) memory.size)
              (func (export "past") (result i32) (i32.load $b (i32.const 65534))))
            """);
        Assert.Equal(12, instance.Call("run").AsInt32());
        Assert.Equal("xy\u0007"u8, instance.GetMemory("a").Buffer.AsSpan(0, 3));
        Assert.Equal((byte)'y', instance.GetMemory("b").Buffer[33]);
        Assert.Equal(21, instance.Call("grow").AsInt32());
        Assert.Equal(1, instance.Call("size").AsInt32());
        Assert.Equal(0, instance.Call("past").AsInt32());
    }

    [Fact]
    public void A64BitAddressOutsideTheMemoryTraps()
    {
        WasmInstance instance = Wat.Load("""
            (module
              (memory i64 1 0x1_0000_0000)
              (func (export "load") (param i64) (result i32) (i32.load (local.get 0)))
              (func (export "far") (param i64) (result i32) (i32.load offset=0xffff_ffff_ffff_ffff (local.get 0)))
              (func (export "store") (param i64) (i32.store (local.get 0) (i32.const 1)))
              (func (export "vector") (param i64) (v128.store (local.get 0) (v128.load (local.get 0))))
              (func (export "fill") (param i64 i64) (memory.fill (local.get 0) (i32.const 1) (local.get 1)))
              (func (export "copy") (param i64 i64 i64) (memory.copy (local.get 0) (local.get 1) (local.get 2)))
              (func (export "grow") (param i64) (result i64) (memory.grow (local.get 0)))
              (func (export "size") (result i64) memory.size))
            """);
        foreach (long address in (long[])[65533, 1L << 32, long.MaxValue, -1, -4])
        {
            Assert.Equal(WasmTrapKind.MemoryOutOfBounds, instance.Trap("load", address));
            Assert.Equal(WasmTrapKind.MemoryOutOfBounds, instance.Trap("store", address));
            Assert.Equal(WasmTrapKind.MemoryOutOfBounds, instance.Trap("vector", address));
            Assert.Equal(WasmTrapKind.MemoryOutOfBounds, instance.Trap("far", address));
        }

        Assert.Equal(WasmTrapKind.MemoryOutOfBounds, instance.Trap("far", 0L));
        Assert.Equal(WasmTrapKind.MemoryOutOfBounds, instance.Trap("fill", 1L << 32, 0L));
        Assert.Equal(WasmTrapKind.MemoryOutOfBounds, instance.Trap("fill", 0L, (1L << 32) + 1));
        Assert.Equal(WasmTrapKind.MemoryOutOfBounds, instance.Trap("copy", 0L, -1L, 1L));
        Assert.Equal(-1L, instance.Call("grow", 1L << 32).AsInt64());
        Assert.Equal(-1L, instance.Call("grow", 40_000L).AsInt64());
        Assert.Equal(1L, instance.Call("grow", 1L).AsInt64());
        Assert.Equal(2L, instance.Call("size").AsInt64());
    }

    [Fact]
    public void A64BitTableIndexOutsideTheTableTraps()
    {
        WasmInstance instance = Wat.Load("""
            (module
              (type $t (func (result i64)))
              (table $f (export "t") i64 2 funcref)
              (elem (table $f) (i64.const 0) func $seven)
              (func $seven (type $t) i64.const 7)
              (func (export "call") (param i64) (result i64) (call_indirect $f (type $t) (local.get 0)))
              (func (export "tail") (param i64) (result i64) (return_call_indirect $f (type $t) (local.get 0)))
              (func (export "isnull") (param i64) (result i32) (ref.is_null (table.get $f (local.get 0))))
              (func (export "fill") (param i64 i64) (table.fill $f (local.get 0) (ref.null func) (local.get 1)))
              (func (export "grow") (param i64) (result i64) (table.grow $f (ref.null func) (local.get 0))))
            """);
        Assert.Equal(7L, instance.Call("call", 0L).AsInt64());
        Assert.Equal(7L, instance.Call("tail", 0L).AsInt64());
        foreach (long index in (long[])[2, 1L << 32, -1])
        {
            Assert.Equal(WasmTrapKind.UndefinedElement, instance.Trap("call", index));
            Assert.Equal(WasmTrapKind.UndefinedElement, instance.Trap("tail", index));
            Assert.Equal(WasmTrapKind.TableOutOfBounds, instance.Trap("isnull", index));
            Assert.Equal(WasmTrapKind.TableOutOfBounds, instance.Trap("fill", index, 1L));
        }

        Assert.Equal(-1L, instance.Call("grow", -1L).AsInt64());
        Assert.Equal(2L, instance.Call("grow", 1L).AsInt64());
        Assert.True(((WasmTableType)instance.GetTable("t").Type).Is64);
    }

    [Fact]
    public void EveryMemoryIsCharged()
    {
        var store = new WasmStore(new WasmLimits { MaxStoreBytes = 1 << 20 });
        Assert.Throws<WasmLimitException>(() => Wat.Load("(module (memory 10) (memory 10))", store: store));
        WasmInstance instance = Wat.Load("""
            (module (memory 1) (memory i64 1)
              (func (export "grow") (result i64) (memory.grow 1 (i64.const 100))))
            """, store: new WasmStore(new WasmLimits { MaxStoreBytes = 1 << 20 }));
        Assert.Equal(-1L, instance.Call("grow").AsInt64());
    }

    [Fact]
    public void AModuleWithTooManyMemoriesIsRefused()
    {
        string memories = string.Concat(Enumerable.Repeat("(memory 0)", 101));
        Assert.Throws<WasmLimitException>(() => WasmModule.Compile(WasmText.ToBinary($"(module {memories})")));
    }

    [Fact]
    public void ImportsMustHaveTheAddressType()
    {
        var store = new WasmStore();
        WasmImports imports = new WasmImports().Add("m", "m", store.CreateMemory(new WasmMemoryType(1) { Is64 = true }));
        Assert.Throws<WasmLinkException>(() => Wat.Load("(module (import \"m\" \"m\" (memory 1)))", imports, store));
        Wat.Load("(module (import \"m\" \"m\" (memory i64 1)))", imports, store);
    }

    // Shared memories among several, with both address types, grown by another store while this one runs.
    [Theory]
    [InlineData(WasmExecutionMode.InterpreterOnly)]
    [InlineData(WasmExecutionMode.Eager)]
    public void ASharedMemoryIsAsLongAsItIsNow(WasmExecutionMode mode)
    {
        var owner = new WasmStore();
        WasmMemory narrow = owner.CreateMemory(new WasmMemoryType(1, 4) { Shared = true });
        WasmMemory wide = owner.CreateMemory(new WasmMemoryType(1, 1UL << 40) { Shared = true, Is64 = true });
        var store = new WasmStore { ExecutionMode = mode };
        WasmImports imports = new WasmImports()
            .Add("m", "n", store.ImportMemory(narrow.Shared!))
            .Add("m", "w", store.ImportMemory(wide.Shared!));
        WasmInstance instance = Wat.Load("""
            (module
              (import "m" "n" (memory $n 1 4 shared))
              (import "m" "w" (memory $w i64 1 0x100_0000_0000 shared))
              (memory $own 1)
              (func (export "load") (param i32) (result i32) (i32.load (local.get 0)))
              (func (export "wide") (param i64) (result i32) (i32.load $w (local.get 0)))
              (func (export "own") (param i32) (result i32) (i32.load $own (local.get 0)))
              (func (export "store") (param i64) (i32.store $w (local.get 0) (i32.const 3)) (i32.store8 (i32.const 0) (i32.const 4)))
              (func (export "vector") (param i64) (v128.store $w (local.get 0) (v128.load $w (i64.const 0))))
              (func (export "copy") (param i64) (memory.copy $n $w (i32.const 0) (local.get 0) (i32.const 4)))
              (func (export "atomic") (param i64) (result i32) (i32.atomic.rmw.add $w (local.get 0) (i32.const 1)))
              (func (export "notify") (param i64) (result i32) (memory.atomic.notify $w (local.get 0) (i32.const 1)))
              (func (export "sizes") (result i64)
                (i64.add (i64.mul (memory.size $w) (i64.const 100))
                  (i64.extend_i32_u (i32.add (i32.mul (memory.size $n) (i32.const 10)) (memory.size $own))))))
            """, imports, store);
        const int past = 65536;
        Assert.Equal(WasmTrapKind.MemoryOutOfBounds, instance.Trap("load", past));
        foreach (string name in (string[])["wide", "store", "vector", "copy", "atomic", "notify"])
        {
            Assert.Equal(WasmTrapKind.MemoryOutOfBounds, instance.Trap(name, (long)past));
            Assert.Equal(WasmTrapKind.MemoryOutOfBounds, instance.Trap(name, 1L << 32));
        }

        Assert.Equal(WasmTrapKind.UnalignedAtomic, instance.Trap("atomic", (1L << 32) + 2));
        Assert.Equal(111L, instance.Call("sizes").AsInt64());
        Assert.Equal(1, narrow.Grow(1));
        Assert.Equal(1, wide.Grow(1));
        Assert.Equal(0, instance.Call("load", past).AsInt32());
        instance.Call("store", (long)past);
        Assert.Equal(3, instance.Call("wide", (long)past).AsInt32());
        Assert.Equal(3, instance.Call("atomic", (long)past).AsInt32());
        instance.Call("vector", (long)past);
        instance.Call("copy", (long)past);
        Assert.Equal(0, instance.Call("notify", (long)past).AsInt32());
        Assert.Equal(221L, instance.Call("sizes").AsInt64());
        Assert.Equal(WasmTrapKind.MemoryOutOfBounds, instance.Trap("own", past));
        Assert.Equal(0, narrow.Span[0]);
        Assert.True(((WasmMemoryType)wide.Type).Is64);
    }
}

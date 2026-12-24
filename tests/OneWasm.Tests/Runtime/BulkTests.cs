namespace RecursiveAI.OneWasm.Tests.Runtime;

public class BulkTests
{
    [Fact]
    public void BulkMemoryChecksBothRangesBeforeWriting()
    {
        WasmInstance instance = Wat.Load("""
            (module
              (memory (export "mem") 1)
              (data $d "abcdef")
              (func (export "init") (param i32 i32 i32) local.get 0 local.get 1 local.get 2 memory.init $d)
              (func (export "drop") data.drop $d)
              (func (export "copy") (param i32 i32 i32) local.get 0 local.get 1 local.get 2 memory.copy)
              (func (export "fill") (param i32 i32 i32) local.get 0 local.get 1 local.get 2 memory.fill))
            """);
        byte[] memory = instance.GetMemory("mem").Buffer;
        instance.Call("init", 0, 1, 4);
        instance.Call("copy", 2, 0, 4);
        Assert.Equal("bcbcde"u8, memory.AsSpan(0, 6));
        instance.Call("fill", 1, 'z', 2);
        Assert.Equal("bzzcde"u8, memory.AsSpan(0, 6));
        Assert.Equal(WasmTrapKind.MemoryOutOfBounds, instance.Trap("fill", 65535, 1, 2));
        Assert.Equal(0, memory[65535]);
        Assert.Equal(WasmTrapKind.MemoryOutOfBounds, instance.Trap("init", 0, 3, 4));
        Assert.Equal(WasmTrapKind.MemoryOutOfBounds, instance.Trap("copy", 0, -1, 2));
        instance.Call("drop");
        instance.Call("init", 0, 0, 0);
        Assert.Equal(WasmTrapKind.MemoryOutOfBounds, instance.Trap("init", 0, 0, 1));
    }

    [Fact]
    public void TableInstructionsAndSeveralTables()
    {
        WasmInstance instance = Wat.Load("""
            (module
              (type $t (func (result i32)))
              (table $a 2 funcref)
              (table $b 1 3 funcref)
              (elem $e func $seven)
              (func $seven (result i32) i32.const 7)
              (func (export "init") (param i32) local.get 0 i32.const 0 i32.const 1 table.init $b $e)
              (func (export "copy") i32.const 1 i32.const 0 i32.const 1 table.copy $a $b)
              (func (export "call") (param i32) (result i32) local.get 0 call_indirect $a (type $t))
              (func (export "grow") (param i32) (result i32) ref.null func local.get 0 table.grow $b)
              (func (export "size") (result i32) table.size $b)
              (func (export "isnull") (param i32) (result i32) local.get 0 table.get $b ref.is_null)
              (func (export "move") (local $r funcref)
                i32.const 0 table.get $b local.set $r
                i32.const 0 local.get $r table.set $a))
            """);
        instance.Call("init", 0);
        instance.Call("copy");
        Assert.Equal(7, instance.Call("call", 1).AsInt32());
        instance.Call("move");
        Assert.Equal(7, instance.Call("call", 0).AsInt32());
        Assert.Equal(1, instance.Call("grow", 2).AsInt32());
        Assert.Equal(-1, instance.Call("grow", 1).AsInt32());
        Assert.Equal(3, instance.Call("size").AsInt32());
        Assert.Equal(1, instance.Call("isnull", 2).AsInt32());
        Assert.Equal(WasmTrapKind.TableOutOfBounds, instance.Trap("isnull", 3));
        Assert.Equal(WasmTrapKind.TableOutOfBounds, instance.Trap("init", 3));
    }

    [Fact]
    public void SeveralValuesMoveThroughEveryTargetOfABranchTable()
    {
        WasmInstance instance = Wat.Load("""
            (module
              (func (export "f") (param i32) (result i32 i32)
                (block $outer (result i32 i32)
                  (block $inner (result i32 i32)
                    i32.const 50 i32.const 1 i32.const 2
                    local.get 0
                    br_table $inner $outer 2)
                  i32.add i32.const 3))
              (func (export "if") (param i32) (result i32 i32)
                i32.const 9 i32.const 8 i32.const 7 local.get 0 br_if 0 drop))
            """);
        Assert.Equal([3, 3], Ints(instance, "f", 0));
        Assert.Equal([1, 2], Ints(instance, "f", 1));
        Assert.Equal([1, 2], Ints(instance, "f", 2));
        Assert.Equal([8, 7], Ints(instance, "if", 1));
        Assert.Equal([9, 8], Ints(instance, "if", 0));
    }

    private static int[] Ints(WasmInstance instance, string name, params WasmValue[] arguments) =>
        [.. instance.GetFunction(name).Invoke(arguments).Select(v => v.AsInt32())];
}

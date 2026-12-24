namespace RecursiveAI.OneWasm.Tests.Runtime;

public class ControlTests
{
    // Shapes where operands are read later than local.get stands, so a wrong shortcut gives a wrong number.
    [Fact]
    public void PendingOperandsSurviveWritesAndBranches()
    {
        WasmInstance instance = Wat.Load("""
            (module
              (func (export "old") (param i32 i32) (result i32)
                local.get 0
                local.get 1 i32.const 1 i32.add local.set 0
                local.get 0 i32.sub)
              (func (export "tee") (param i32) (result i32)
                local.get 0
                local.get 0 i32.const 2 i32.mul local.tee 0
                i32.add local.get 0 i32.add)
              (func (export "swap") (param i32 i32) (result i32)
                local.get 0 local.get 1 local.set 0 local.set 1
                local.get 0 i32.const 10 i32.mul local.get 1 i32.add)
              (func (export "select") (param i32) (result i32)
                i32.const 7 i32.const 9 local.get 0 select)
              (func (export "if") (param i32 i32) (result i32)
                local.get 0
                (if (result i32) (i32.gt_s (local.get 0) (local.get 1))
                  (then (local.set 0 (i32.const 100)) (i32.const 1))
                  (else (i32.const 2)))
                i32.add)
              (func (export "brif") (param i32) (result i32)
                (block (result i32)
                  i32.const 5
                  (block (result i32)
                    local.get 0
                    local.get 0 i32.eqz
                    br_if 1
                    local.get 0 i32.const 3 i32.lt_u
                    br_if 0
                    drop i32.const 6
                    br 0)
                  i32.add))
              (func (export "table") (param i32) (result i32)
                (block $outer (result i32)
                  i32.const 1000
                  (block $a (result i32)
                    (block $b (result i32)
                      i32.const 1 local.get 0 br_table $b $a $outer 3)
                    i32.const 10 i32.add br $a)
                  i32.add))
              (func (export "sum") (param $n i32) (result i32) (local $sum i32)
                (block $done
                  (loop $next
                    (br_if $done (i32.eqz (local.get $n)))
                    (local.set $sum (i32.add (local.get $sum) (local.get $n)))
                    (local.set $n (i32.sub (local.get $n) (i32.const 1)))
                    (br $next)))
                local.get $sum))
            """);
        Assert.Equal(1, instance.Call("old", 10, 8).AsInt32());
        Assert.Equal(15, instance.Call("tee", 3).AsInt32());
        Assert.Equal(43, instance.Call("swap", 3, 4).AsInt32());
        Assert.Equal(7, instance.Call("select", 1).AsInt32());
        Assert.Equal(9, instance.Call("select", 0).AsInt32());
        Assert.Equal(6, instance.Call("if", 5, 1).AsInt32());
        Assert.Equal(3, instance.Call("if", 1, 5).AsInt32());
        Assert.Equal(0, instance.Call("brif", 0).AsInt32());
        Assert.Equal(7, instance.Call("brif", 2).AsInt32());
        Assert.Equal(11, instance.Call("brif", 4).AsInt32());
        Assert.Equal(1011, instance.Call("table", 0).AsInt32());
        Assert.Equal(1001, instance.Call("table", 1).AsInt32());
        Assert.Equal(1, instance.Call("table", 2).AsInt32());
        Assert.Equal(1, instance.Call("table", 9).AsInt32());
        Assert.Equal(5050, instance.Call("sum", 100).AsInt32());
    }

    [Fact]
    public void SeveralValuesCrossBlocksBranchesAndCalls()
    {
        WasmInstance instance = Wat.Load("""
            (module
              (func $pair (param i32) (result i32 i32) local.get 0 i32.const 1)
              (func (export "f") (param i32) (result i32 i32)
                (block (result i32 i32)
                  i32.const 99
                  local.get 0 call $pair
                  local.get 0
                  br_table 0 1))
              (func (export "g") (param i32) (result i32 i32)
                i32.const 4 i32.const 5
                local.get 0
                (if (param i32 i32) (result i32 i32) (then i32.add i32.const 0))))
            """);
        Assert.Equal([0, 1], Ints(instance, "f", 0));
        Assert.Equal([1, 1], Ints(instance, "f", 1));
        Assert.Equal([9, 0], Ints(instance, "g", 1));
        Assert.Equal([4, 5], Ints(instance, "g", 0));
    }

    [Fact]
    public void CallIndirectTrapsOnEachBadElement()
    {
        WasmInstance instance = Wat.Load("""
            (module
              (type $none (func (result i32)))
              (table 3 funcref)
              (elem (i32.const 0) $one $other)
              (func $one (result i32) i32.const 1)
              (func $other (param i32))
              (func (export "f") (param i32) (result i32) local.get 0 call_indirect (type $none)))
            """);
        Assert.Equal(1, instance.Call("f", 0).AsInt32());
        Assert.Equal(WasmTrapKind.IndirectCallTypeMismatch, instance.Trap("f", 1));
        Assert.Equal(WasmTrapKind.UninitializedElement, instance.Trap("f", 2));
        Assert.Equal(WasmTrapKind.UndefinedElement, instance.Trap("f", -1));
    }

    private static int[] Ints(WasmInstance instance, string name, params WasmValue[] arguments) =>
        [.. instance.GetFunction(name).Invoke(arguments).Select(v => v.AsInt32())];
}

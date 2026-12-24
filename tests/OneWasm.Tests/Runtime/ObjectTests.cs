using RecursiveAI.OneWasm.Text;

namespace RecursiveAI.OneWasm.Tests.Runtime;

/// <summary>What the official scripts do not show: charging, limits, stores, module boundaries and tail calls.</summary>
public class ObjectTests
{
    private const string Churn =
        """
        (module
          (type $node (struct (field (mut i8)) (field i16) (field i64) (field (mut (ref null $node)))))
          (type $bytes (array (mut i8)))
          (type $list (array (mut (ref null $node))))
          (global $kept (mut (ref null $node)) (ref.null $node))
          (func (export "churn") (param $n i32)
            (loop $next
              (drop (struct.new $node (i32.const 1) (i32.const 2) (i64.const 3) (ref.null $node)))
              (drop (array.new_default $bytes (i32.const 100)))
              (br_if $next (local.tee $n (i32.sub (local.get $n) (i32.const 1))))))
          (func (export "keep") (param $n i32)
            (loop $next
              (global.set $kept (struct.new $node (i32.const -1) (i32.const -2) (i64.const -3) (global.get $kept)))
              (br_if $next (local.tee $n (i32.sub (local.get $n) (i32.const 1))))))
          (func (export "sum") (result i64)
            (local $at (ref null $node)) (local $sum i64)
            (local.set $at (global.get $kept))
            (block $done
              (loop $next
                (br_if $done (ref.is_null (local.get $at)))
                (local.set $sum (i64.add (local.get $sum) (i64.add (struct.get $node 2 (local.get $at))
                  (i64.extend_i32_s (i32.add (struct.get_s $node 0 (local.get $at)) (struct.get_u $node 1 (local.get $at)))))))
                (local.set $at (struct.get $node 3 (local.get $at)))
                (br $next)))
            (local.get $sum))
          (func (export "huge") (param i32) (result i32) (array.len (array.new_default $bytes (local.get 0))))
          (func (export "hugeList") (param i32) (result i32) (array.len (array.new_default $list (local.get 0)))))
        """;

    [Fact]
    public void CollectedObjectsGiveTheirBytesBack()
    {
        var store = new WasmStore(new WasmLimits { MaxStoreBytes = 4 << 20 });
        WasmInstance instance = Wat.Load(Churn, store: store);

        // Far more than the limit is allocated, a little at a time.
        instance.Call("churn", 500_000);
        Assert.InRange(store.AllocatedBytes, 0, 4 << 20);

        instance.Call("keep", 1_000);
        Assert.Equal(1_000 * (-3L - 1 + 0xFFFE), instance.Call("sum").AsInt64());
    }

    [Fact]
    public void ObjectsInUseEndAtTheStoreLimit()
    {
        var store = new WasmStore(new WasmLimits { MaxStoreBytes = 4 << 20 });
        WasmInstance instance = Wat.Load(Churn, store: store);

        WasmLimitException error = Assert.Throws<WasmLimitException>(() => instance.Call("keep", 10_000_000));
        Assert.Equal(WasmLimitKind.Memory, error.Kind);
    }

    [Theory]
    [InlineData("huge", -1)]
    [InlineData("huge", int.MaxValue)]
    [InlineData("hugeList", -1)]
    public void AnEnormousArrayIsRefused(string function, int length)
    {
        WasmInstance instance = Wat.Load(Churn);

        Assert.Equal(WasmLimitKind.Memory, Assert.Throws<WasmLimitException>(() => instance.Call(function, length)).Kind);
    }

    [Fact]
    public void TailCallsUseNoFrame()
    {
        var store = new WasmStore(new WasmLimits { MaxCallDepth = 8 });
        WasmInstance first = Wat.Load(
            """
            (module
              (type $step (func (param i32 i32) (result i32)))
              (table (export "t") 2 funcref)
              (func $even (export "even") (param i32 i32) (result i32)
                (if (i32.eqz (local.get 0)) (then (return (local.get 1))))
                (return_call_indirect (type $step) (i32.sub (local.get 0) (i32.const 1)) (local.get 1) (i32.const 1))))
            """,
            store: store);
        var imports = new WasmImports();
        imports.Add("a", "even", first.GetFunction("even"));
        imports.Add("a", "t", first.GetTable("t"));
        imports.Add("a", "end", store.CreateFunction<int, int, int>((_, carried) => carried + 1));
        WasmInstance second = Wat.Load(
            """
            (module
              (type $step (func (param i32 i32) (result i32)))
              (import "a" "even" (func $even (type $step)))
              (import "a" "t" (table 2 funcref))
              (import "a" "end" (func $end (type $step)))
              (elem (i32.const 1) $odd)
              (elem declare func $even $end)
              (func $odd (type $step) (local i64 i64 i64)
                (if (i32.eqz (local.get 0))
                  (then (return_call_ref $step (local.get 0) (local.get 1) (ref.func $end))))
                (return_call_ref $step
                  (i32.sub (local.get 0) (i32.const 1)) (i32.add (local.get 1) (i32.const 1)) (ref.func $even)))
              (func (export "run") (param i32) (result i32) (return_call $odd (local.get 0) (i32.const 0)))
              (func $forever (export "forever") (return_call $forever)))
            """,
            imports,
            store);

        // An odd count ends in the first module; an even one in the second, which hands its frame to the host.
        Assert.Equal(50_000, second.Call("run", 99_999).AsInt32());
        Assert.Equal(50_001, second.Call("run", 100_000).AsInt32());

        store.RemainingWork = 10_000;
        Assert.Equal(WasmLimitKind.Work, Assert.Throws<WasmLimitException>(() => second.Call("forever")).Kind);
    }

    [Fact]
    public void TypesAreTheSameAcrossModulesAndReferencesStayInTheirStore()
    {
        const string Types = "(rec (type $a (sub (struct (field i32) (field (ref null $b))))) (type $b (struct)))";
        var store = new WasmStore();
        WasmInstance maker = Wat.Load(
            $$"""(module {{Types}} (func (export "make") (result (ref $a)) (struct.new $a (i32.const 7) (ref.null $b))))""",
            store: store);
        WasmInstance reader = Wat.Load(
            $$"""
            (module {{Types}}
              (func (export "read") (param anyref) (result i32) (struct.get $a 0 (ref.cast (ref $a) (local.get 0))))
              (func (export "take") (param (ref $a))))
            """,
            store: store);

        WasmValue made = maker.Call("make");
        Assert.False(made.Type.IsNullable);
        Assert.Equal(7, reader.Call("read", made).AsInt32());
        reader.Call("take", made);
        Assert.Throws<ArgumentException>(() => reader.Call("take", WasmValue.Default(made.Type)));
        Assert.Throws<ArgumentException>(() => reader.Call("take", WasmValue.FromReference(WasmValueType.AnyRef, "text")));
        Assert.Throws<ArgumentException>(() => reader.Call("read", WasmValue.FromExternal("text")));
        Assert.Equal(WasmTrapKind.CastFailure, reader.Trap("read", WasmValue.FromReference(WasmValueType.AnyRef, "text")));

        WasmInstance elsewhere = Wat.Load(
            $$"""(module {{Types}} (func (export "take") (param (ref null $a))))""");
        Assert.Throws<ArgumentException>(() => elsewhere.Call("take", made));
    }

    [Fact]
    public void DeepSubtypeChainsAndLongOperandListsAreRefused()
    {
        string chain = string.Concat(Enumerable.Range(1, 64).Select(i => $"(type (sub {i - 1} (struct)))"));
        Assert.Equal(WasmLimitKind.Types, Limit($"(module (type (sub (struct))) {chain})"));
        Assert.Equal(
            WasmLimitKind.Types,
            Limit("(module (type (array i32)) (func unreachable (drop (array.new_fixed 0 4000000000))))"));

        static WasmLimitKind Limit(string text) =>
            Assert.Throws<WasmLimitException>(() => WasmModule.Compile(WasmText.ToBinary(text))).Kind;
    }
}

/// <summary>Cases the official scripts leave out.</summary>
public class ObjectEdgeTests
{
    [Fact]
    public void ReturnedFramesDoNotHoldObjectsAgainstTheLimit()
    {
        WasmInstance instance = Wat.Load(
            """
            (module
              (type $bytes (array (mut i8)))
              (func $big (local i32 i32 i32 i32 i32 i32 i32 i32) (local $held (ref null $bytes))
                (local.set $held (array.new_default $bytes (i32.const 700000))))
              (func (export "run") (result i32)
                (call $big)
                (array.len (array.new_default $bytes (i32.const 700000)))))
            """,
            store: new WasmStore(new WasmLimits { MaxStoreBytes = 1 << 20 }));

        Assert.Equal(700000, instance.Call("run").AsInt32());
    }

    [Theory]
    [InlineData("funcref")]
    [InlineData("exnref")]
    public void AHostObjectIsNotAFunctionOrAnException(string type)
    {
        WasmInstance instance = Wat.Load($"(module (func (export \"take\") (param {type})))");
        WasmValueType wanted = type == "funcref" ? WasmValueType.FuncRef : WasmValueType.ExnRef;

        Assert.Throws<ArgumentException>(() => instance.Call("take", WasmValue.FromReference(wanted, "text")));
    }

    [Fact]
    public void AConversionInUnreachableCodeMayBeNonNull() => Wat.Load(
        """
        (module
          (func (result (ref any)) (unreachable) (any.convert_extern))
          (func (result (ref extern)) (unreachable) (extern.convert_any)))
        """);

    [Fact]
    public void StructuresInUnreachableCodeNeedNoOperands() => Wat.Load(
        """
        (module
          (type $pair (struct (field i32) (field i64)))
          (func (result (ref $pair)) (unreachable) (struct.new $pair))
          (func (result (ref $pair)) (unreachable) (i64.const 1) (struct.new $pair)))
        """);
}

namespace RecursiveAI.OneWasm.Tests.Runtime;

// What the official scripts cannot say: the host's side, limits and depth.
public class ExceptionTests
{
    private const string Guest = """
        (module
          (import "host" "run" (func $run))
          (tag $t (export "t") (param i32))
          (global (export "seen") (mut i32) (i32.const 0))
          (table $kept 1 exnref)
          (func (export "throw") (param i32) local.get 0 throw $t)
          (func (export "catch") (result i32)
            (try (result i32) (do call $run i32.const -1) (catch $t)))
          (func (export "catch_all") (result i32)
            (try (result i32) (do call $run i32.const -1) (catch_all i32.const -2)))
          (func (export "observe") (result i32)
            try call $run catch_all i32.const 1 global.set 0 rethrow 0 end
            i32.const 0)
          (func (export "tail") (result i32)
            (try (result i32) (do return_call $run_result) (catch_all i32.const 3)))
          (func $run_result (result i32) call $run i32.const 9)
          (func (export "tail_host")
            (block (try_table (catch_all 0) return_call $run)))
          (func $deep (param i32)
            (if (local.get 0) (then (call $deep (i32.sub (local.get 0) (i32.const 1))))
              (else (throw $t (i32.const 7)))))
          (func (export "deep") (param i32) (result i32)
            (block $h (result i32)
              (try_table (catch $t $h) (call $deep (local.get 0)))
              i32.const -1))
          (func (export "spin")
            (loop $again (try_table (catch_all $again) i32.const 0 throw $t) unreachable)
            unreachable)
          (func (export "spin_caught")
            (loop $again
              (try (do (throw $t (i32.const 0))) (catch $t drop br $again))))
          (func (export "hoard") (local $e exnref)
            (loop $again
              (block $h (result i32 exnref)
                (try_table (catch_ref $t $h) (throw $t (i32.const 1)))
                unreachable)
              local.set $e
              drop
              (drop (table.grow $kept (local.get $e) (i32.const 1)))
              br $again))
          (func (export "null") ref.null exn throw_ref)
          (func $down (export "down") (param i32) (result i32)
            (if (result i32) (i32.eqz (local.get 0))
              (then i32.const 42)
              (else (return_call $down (i32.sub (local.get 0) (i32.const 1)))))))
        """;

    private static (WasmInstance Instance, WasmStore Store) Load(Action<WasmCaller> run, WasmLimits? limits = null)
    {
        var store = new WasmStore(limits);
        var imports = new WasmImports().Add("host", "run", store.CreateFunction(
            new WasmFunctionType([], []), (caller, _, _) => run(caller)));
        return (Wat.Load(Guest, imports, store), store);
    }

    [Fact]
    public void AnExceptionKeepsItsIdentityThroughHostAndGuest()
    {
        WasmThrownException? thrown = null;
        WasmInstance? instance = null;
        (instance, _) = Load(_ => throw thrown!);
        thrown = new WasmThrownException(instance.GetTag("t"), 5);

        Assert.Equal(5, instance.Call("catch").AsInt32());
        Assert.Equal(-2, instance.Call("catch_all").AsInt32());
        Assert.Same(thrown, Assert.Throws<WasmThrownException>(() => instance.Call("observe")));
        Assert.Equal(1, instance.GetGlobal("seen").Value.AsInt32());

        // A tail call has given up the frame and its handlers.
        Assert.Same(thrown, Assert.Throws<WasmThrownException>(() => instance.Call("tail")));
        Assert.Same(thrown, Assert.Throws<WasmThrownException>(() => instance.Call("tail_host")));
    }

    [Fact]
    public void AnExceptionFromANestedCallIsCaughtOutside()
    {
        WasmInstance? instance = null;
        (instance, _) = Load(_ => instance!.Call("throw", 11));

        Assert.Equal(11, instance.Call("catch").AsInt32());
        WasmThrownException escaped = Assert.Throws<WasmThrownException>(() => instance.Call("throw", 12));
        Assert.Same(instance.GetTag("t"), escaped.Tag);
        Assert.Equal(12, Assert.Single(escaped.Values).AsInt32());
    }

    [Fact]
    public void CatchAllLeavesTrapsLimitsAndOtherExceptionsAlone()
    {
        Action<WasmCaller> run = _ => throw new InvalidOperationException();
        (WasmInstance instance, WasmStore store) = Load(caller => run(caller));
        Assert.Throws<InvalidOperationException>(() => instance.Call("catch_all"));

        run = _ => instance.Call("null");
        Assert.Equal(WasmTrapKind.NullReference, instance.Trap("catch_all"));

        run = _ =>
        {
            store.Terminate();
            instance.Call("null");
        };
        var error = Assert.Throws<WasmLimitException>(() => instance.Call("catch_all"));
        Assert.Equal(WasmLimitKind.Terminated, error.Kind);
    }

    [Theory]
    [InlineData("(func (try (do) (catch_all) (delegate 0)))")]
    [InlineData("(func (try (do) (delegate 0) (catch_all)))")]
    [InlineData("(func try catch_all delegate 0)")]
    [InlineData("(tag $e) (func (try (do) (catch $e) (delegate 0)))")]
    [InlineData("(tag $e) (func try catch $e delegate 0)")]
    [InlineData("(func (try (do) catch_all))")]
    public void MisplacedClausesAreNotText(string text) =>
        Assert.Throws<WasmCompileException>(() => RecursiveAI.OneWasm.Text.WasmText.ToBinary(text));

    [Fact]
    public void BothSpellingsOfTheOlderFormAreTheSameModule()
    {
        const string Tags = "(tag $e (param i32)) (func (result i32) ";

        Assert.Equal(
            RecursiveAI.OneWasm.Text.WasmText.ToBinary(
                Tags + "try $l (result i32) i32.const 1 catch $e catch_all try nop delegate $l i32.const 2 end)"),
            RecursiveAI.OneWasm.Text.WasmText.ToBinary(
                Tags + "(try $l (result i32) (do i32.const 1) (catch $e) (catch_all (try (do nop) (delegate $l)) i32.const 2)))"));
    }

    [Fact]
    public void UnwindingAndTailCallsNeedNoHostStack()
    {
        (WasmInstance instance, _) = Load(_ => { }, new WasmLimits { MaxCallDepth = 1_000_000 });

        Assert.Equal(7, instance.Call("deep", 500_000).AsInt32());
        Assert.Equal(42, instance.Call("down", 3_000_000).AsInt32());
    }

    [Theory]
    [InlineData("spin")]
    [InlineData("spin_caught")]
    public void ThrowingInALoopUsesUpTheWorkBudget(string name)
    {
        (WasmInstance instance, _) = Load(_ => { }, new WasmLimits { MaxWork = 100_000 });

        Assert.Equal(WasmLimitKind.Work, Assert.Throws<WasmLimitException>(() => instance.Call(name)).Kind);
    }

    [Fact]
    public void KeptExceptionsAreChargedToTheStore()
    {
        (WasmInstance instance, _) = Load(_ => { }, new WasmLimits { MaxStoreBytes = 4 << 20 });

        Assert.Equal(WasmLimitKind.Memory, Assert.Throws<WasmLimitException>(() => instance.Call("hoard")).Kind);
    }
}

using System.Diagnostics;
using System.Runtime.ExceptionServices;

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
    public void TagsOfOneTypeShareItsDescription()
    {
        WasmModule module = WasmModule.Compile(RecursiveAI.OneWasm.Text.WasmText.ToBinary("""
            (module
              (type $v (func (param i32 i64)))
              (import "m" "a" (tag (type $v)))
              (import "m" "b" (tag (type $v)))
              (tag (export "c") (type $v))
              (tag (export "d") (type $v)))
            """));
        var store = new WasmStore();
        WasmTag given = store.CreateTag(new WasmTagType(WasmValueType.I32, WasmValueType.I64));
        WasmInstance instance = store.Instantiate(module, new WasmImports().Add("m", "a", given).Add("m", "b", given));

        WasmExternType type = module.Imports[0].Type;
        Assert.Same(type, module.Imports[1].Type);
        Assert.Same(type, module.Exports[0].Type);
        Assert.Same(type, module.Exports[1].Type);
        Assert.Same(type, instance.GetTag("c").TagType);
        Assert.Same(type, instance.GetTag("d").TagType);
    }

    [Fact]
    public void ALongSearchForAHandlerCanBeStoppedPartway()
    {
        // Each of 100 frames is in a try with 100 clauses that do not match: 10,000 to look at for one throw.
        string misses = string.Concat(Enumerable.Repeat("(catch $other)", 100));
        WasmImports imports = new();
        var store = new WasmStore { CheckpointInterval = 1_000 };
        Action run = () => { };
        imports.Add("host", "run", store.CreateFunction(new WasmFunctionType([], []), (_, _, _) => run()));
        WasmInstance instance = Wat.Load(
            $"""
            (module
              (import "host" "run" (func $run))
              (tag $t) (tag $other)
              (func $deep (param i32)
                (try
                  (do (if (local.get 0) (then (call $deep (i32.sub (local.get 0) (i32.const 1)))) (else (throw $t))))
                  {misses}))
              (func (export "search") (result i32)
                (try (result i32) (do (call $deep (i32.const 99)) i32.const -1) (catch $t i32.const 1)))
              (func (export "around") (result i32)
                (try (result i32) (do call $run (throw $t)) (catch $t i32.const 2))))
            """,
            imports,
            store);

        int checkpoints = 0;
        store.Checkpoint = () =>
        {
            if (++checkpoints == 5)
            {
                throw new TimeoutException();
            }
        };
        Assert.Throws<TimeoutException>(() => instance.Call("search"));

        // A host function can take the stop, from the middle of a nested call's search, and go on.
        checkpoints = 0;
        bool stopped = false;
        run = () =>
        {
            Assert.Throws<TimeoutException>(() => instance.Call("search"));
            stopped = true;
        };
        Assert.Equal(2, instance.Call("around").AsInt32());
        Assert.True(stopped);

        store.Checkpoint = null;
        Assert.Equal(1, instance.Call("search").AsInt32());
    }

    [Fact]
    public void AnotherStoresExceptionPassesThroughEveryHandler()
    {
        (WasmInstance other, _) = Load(_ => { });
        (WasmInstance instance, _) = Load(_ => other.Call("throw", 3));

        foreach (string name in (string[])["catch", "catch_all", "observe", "tail_host"])
        {
            WasmThrownException escaped = Assert.Throws<WasmThrownException>(() => instance.Call(name));
            Assert.Same(other.GetTag("t"), escaped.Tag);
        }

        Assert.Equal(0, instance.GetGlobal("seen").Value.AsInt32());
    }

    [Fact]
    public void KeptExceptionsAreChargedToTheStore()
    {
        (WasmInstance instance, _) = Load(_ => { }, new WasmLimits { MaxStoreBytes = 4 << 20 });

        Assert.Equal(WasmLimitKind.Memory, Assert.Throws<WasmLimitException>(() => instance.Call("hoard")).Kind);
    }

    // The trace of an exception that has unwound compiled frames has an entry for each. It is charged a fixed
    // amount, so a handler that keeps it must not keep that trace.
    [Theory]
    [InlineData(WasmExecutionMode.InterpreterOnly)]
    [InlineData(WasmExecutionMode.Eager)]
    public void AKeptExceptionDoesNotKeepTheTraceOfTheFramesItLeft(WasmExecutionMode mode)
    {
        Exception? held = null;
        ExceptionDispatchInfo? failed = null;
        var thread = new Thread(
            () =>
            {
                try
                {
                    var store = new WasmStore { ExecutionMode = mode };
                    WasmTag tag = store.CreateTag(new WasmTagType());
                    var imports = new WasmImports();
                    imports.Add("m", "h", store.CreateFunction(
                        new WasmFunctionType([], []), (_, _, _) => throw new WasmThrownException(tag)));
                    WasmInstance instance = Wat.Load(
                        """
                        (module (import "m" "h" (func $h))
                          (table (export "t") 1 exnref)
                          (func $deep (param i32)
                            (if (local.get 0)
                              (then (call $deep (i32.sub (local.get 0) (i32.const 1))))
                              (else (call $h))))
                          (func (export "f") (local exnref)
                            (block $c (result exnref)
                              (try_table (catch_all_ref $c) (call $deep (i32.const 5000)))
                              (unreachable))
                            (local.set 0)
                            (table.set 0 (i32.const 0) (local.get 0))))
                        """,
                        imports,
                        store);
                    instance.Call("f");
                    held = (Exception?)instance.GetTable("t").Get(0).AsReference();
                }
                catch (Exception error)
                {
                    failed = ExceptionDispatchInfo.Capture(error);
                }
            },
            64 << 20);
        thread.Start();
        thread.Join();
        failed?.Throw();

        Assert.InRange(new StackTrace(held!).FrameCount, 0, 100);
    }
}

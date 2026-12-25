namespace RecursiveAI.OneWasm.Tests.Runtime;

public class StoreTests
{
    private const string Recursion = """
        (module
          (func $down (export "down") (param i32) (result i32)
            local.get 0
            (if (result i32)
              (then local.get 0 i32.const 1 i32.sub call $down i32.const 1 i32.add)
              (else i32.const 0)))
          (func (export "forever") (loop br 0)))
        """;

    [Fact]
    public void MemoryBoundsCountOffsetAndAddressBeyond32Bits()
    {
        WasmInstance instance = Wat.Load("""
            (module
              (memory (export "mem") 1 2)
              (data (i32.const 65532) "\01\02\03\04")
              (func (export "load") (param i32) (result i32) local.get 0 i32.load)
              (func (export "far") (param i32) (result i32) local.get 0 i32.load8_u offset=0xffffffff)
              (func (export "store") (param i32) local.get 0 i64.const -1 i64.store)
              (func (export "grow") (param i32) (result i32) local.get 0 memory.grow))
            """);
        Assert.Equal(0x04030201, instance.Call("load", 65532).AsInt32());
        Assert.Equal(WasmTrapKind.MemoryOutOfBounds, instance.Trap("load", 65533));
        Assert.Equal(WasmTrapKind.MemoryOutOfBounds, instance.Trap("load", -1));
        Assert.Equal(WasmTrapKind.MemoryOutOfBounds, instance.Trap("far", 1));
        Assert.Equal(WasmTrapKind.MemoryOutOfBounds, instance.Trap("store", 65529));
        Assert.Equal(1, instance.GetMemory("mem").Buffer[65532]);
        Assert.Equal(-1, instance.Call("grow", 2).AsInt32());
        Assert.Equal(-1, instance.Call("grow", -1).AsInt32());
        Assert.Equal(1, instance.Call("grow", 1).AsInt32());
        Assert.Equal(0, instance.Call("load", 65536).AsInt32());
    }

    [Fact]
    public void AMemoryGrownByAHostCallIsSeenAtOnce()
    {
        var store = new WasmStore();
        WasmInstance? instance = null;
        var imports = new WasmImports().Add("h", "grow", store.CreateFunction(() =>
        {
            WasmMemory memory = instance!.GetMemory("mem");
            memory.Grow(1);
            memory.Buffer[65536] = 42;
        }));
        instance = Wat.Load(
            """
            (module
              (import "h" "grow" (func $grow))
              (memory (export "mem") 1)
              (func (export "f") (result i32) i32.const 0 i32.load drop call $grow i32.const 65536 i32.load8_u))
            """,
            imports,
            store);
        Assert.Equal(42, instance.Call("f").AsInt32());
    }

    [Fact]
    public void HostCallsBackIntoTheStoreAndExceptionsPassThrough()
    {
        var store = new WasmStore();
        WasmInstance? instance = null;
        var imports = new WasmImports().Add("h", "f", store.CreateFunction((int n) =>
            n < 0 ? throw new FormatException() : n == 0 ? 0 : instance!.Call("f", n - 1).AsInt32()));
        instance = Wat.Load(
            """
            (module
              (import "h" "f" (func $h (param i32) (result i32)))
              (func (export "f") (param i32) (result i32) (local i32)
                local.get 0 local.set 1
                local.get 0 call $h local.get 1 i32.add))
            """,
            imports,
            store);
        Assert.Equal(5050, instance.Call("f", 100).AsInt32());
        Assert.Throws<FormatException>(() => instance.Call("f", -1));
        Assert.Equal(6, instance.Call("f", 3).AsInt32());

        // Recursion through the host uses the host's stack, which must end in a limit and not a crash.
        var limit = Assert.Throws<WasmLimitException>(() => instance.Call("f", int.MaxValue));
        Assert.Equal(WasmLimitKind.CallDepth, limit.Kind);
        Assert.Equal(6, instance.Call("f", 3).AsInt32());
    }

    [Fact]
    public void DeepRecursionStopsAtTheDepthLimit()
    {
        WasmInstance instance = Wat.Load(Recursion, store: new WasmStore(new WasmLimits { MaxCallDepth = 100_000 }));
        Assert.Equal(99_999, instance.Call("down", 99_999).AsInt32());
        var limit = Assert.Throws<WasmLimitException>(() => instance.Call("down", 100_000));
        Assert.Equal(WasmLimitKind.CallDepth, limit.Kind);
        Assert.Equal(5, instance.Call("down", 5).AsInt32());

        WasmInstance small = Wat.Load(Recursion, store: new WasmStore(new WasmLimits { MaxStackSlots = 1000 }));
        limit = Assert.Throws<WasmLimitException>(() => small.Call("down", 10_000));
        Assert.Equal(WasmLimitKind.CallDepth, limit.Kind);
    }

    [Fact]
    public void ATrapInANestedCallLeavesTheStoreUsable()
    {
        WasmInstance instance = Wat.Load("""
            (module
              (func $c (param i32) (result i32) i32.const 1 local.get 0 i32.div_u)
              (func $b (param i32) (result i32) local.get 0 call $c)
              (func (export "a") (param i32) (result i32) local.get 0 call $b))
            """);
        Assert.Equal(WasmTrapKind.IntegerDivideByZero, instance.Trap("a", 0));
        Assert.Equal(1, instance.Call("a", 1).AsInt32());
    }

    [Fact]
    public async Task TerminateStopsAnEndlessLoop()
    {
        WasmInstance instance = Wat.Load(Recursion);
        Task<WasmLimitException> running = Task.Run(
            () => Assert.Throws<WasmLimitException>(() => instance.Call("forever")), TestContext.Current.CancellationToken);
        await Task.Delay(50, TestContext.Current.CancellationToken);
        instance.Store.Terminate();
        WasmLimitException limit = await running.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        Assert.Equal(WasmLimitKind.Terminated, limit.Kind);
        Assert.Throws<WasmLimitException>(() => instance.Call("down", 1));
    }

    [Fact]
    public void WorkTimeAndCheckpointStopCode()
    {
        WasmInstance instance = Wat.Load(Recursion, store: new WasmStore(new WasmLimits { MaxWork = 1000 }));
        WasmStore store = instance.Store;
        Assert.Equal(9, instance.Call("down", 9).AsInt32());
        Assert.Equal(990, store.RemainingWork);
        Assert.Equal(WasmLimitKind.Work, Assert.Throws<WasmLimitException>(() => instance.Call("forever")).Kind);
        Assert.Equal(0, store.RemainingWork);
        store.RemainingWork = long.MaxValue;

        int calls = 0;
        store.CheckpointInterval = 100;
        store.Checkpoint = () =>
        {
            if (++calls == 3)
            {
                throw new FormatException();
            }
        };
        Assert.Throws<FormatException>(() => instance.Call("forever"));
        Assert.InRange(store.RemainingWork, long.MaxValue - 300, long.MaxValue - 100);
        store.Checkpoint = null;
        Assert.Equal(5, instance.Call("down", 5).AsInt32());

        // Long enough that the short call below, with its translation and compiling, cannot reach it.
        WasmInstance timed = Wat.Load(
            Recursion, store: new WasmStore(new WasmLimits { MaxExecutionTime = TimeSpan.FromSeconds(5) }));
        using var backstop = new Timer(_ => timed.Store.Terminate(), null, TimeSpan.FromSeconds(60), Timeout.InfiniteTimeSpan);
        Assert.Equal(WasmLimitKind.Time, Assert.Throws<WasmLimitException>(() => timed.Call("forever")).Kind);
        Assert.Equal(5, timed.Call("down", 5).AsInt32());
    }

    [Fact]
    public void MemoryIsRefusedPastTheStoreLimit()
    {
        var store = new WasmStore(new WasmLimits { MaxStoreBytes = 1 << 20 });
        WasmMemory memory = store.CreateMemory(new WasmMemoryType(1));
        Assert.Equal(-1, memory.Grow(16));
        Assert.Equal(1, memory.Grow(1));
        Assert.Throws<WasmLimitException>(() => store.CreateMemory(new WasmMemoryType(15)));
        Assert.Throws<WasmLimitException>(() => store.CreateTable(
            new WasmTableType(WasmValueType.FuncRef, 1_000_000), WasmValue.FromFunction(null)));
        GC.KeepAlive(memory);
    }

    [Fact]
    public void AFunctionIsOneObjectWhereverItIsSeen()
    {
        var store = new WasmStore();
        WasmFunction host = store.CreateFunction(() => { });
        WasmInstance instance = Wat.Load(
            """
            (module
              (import "h" "f" (func $h))
              (table (export "table") 2 funcref)
              (elem (i32.const 0) $h $own)
              (func $own (export "own"))
              (export "again" (func $h))
              (func (export "ref") (result funcref) ref.func $own))
            """,
            new WasmImports().Add("h", "f", host),
            store);
        WasmTable table = instance.GetTable("table");
        Assert.Same(host, instance.GetFunction("again"));
        Assert.Same(host, table.Get(0).AsFunction());
        Assert.Same(instance.GetFunction("own"), table.Get(1).AsFunction());
        Assert.Same(instance.GetFunction("own"), instance.Call("ref").AsFunction());
    }

    [Fact]
    public void GrowingByNoPagesStillRaisesGrown()
    {
        WasmInstance instance = Wat.Load(
            """(module (memory (export "mem") 1 1) (func (export "grow") (result i32) i32.const 0 memory.grow))""");
        int raised = 0;
        instance.GetMemory("mem").Grown += _ => raised++;
        Assert.Equal(1, instance.Call("grow").AsInt32());
        Assert.Equal(1, instance.GetMemory("mem").Grow(0));
        Assert.Equal(2, raised);
    }

    [Fact]
    public void AGrownHandlerMayCallBackIntoTheStore()
    {
        var store = new WasmStore(new WasmLimits { MaxStackSlots = 5000 });
        WasmInstance instance = Wat.Load(
            """
            (module
              (memory (export "mem") 1)
              (func $down (export "down") (param i32)
                local.get 0 (if (then local.get 0 i32.const 1 i32.sub call $down)))
              (func (export "f") (result i32)
                (local $n i32)
                i32.const 0 memory.grow drop
                (loop $next
                  i32.const 0 memory.grow drop
                  (br_if $next (i32.lt_u (local.tee $n (i32.add (local.get $n) (i32.const 1))) (i32.const 1000))))
                i32.const 1 memory.grow))
            """,
            store: store);

        // Deeper than the stack's first size, so that the handler replaces it.
        instance.GetMemory("mem").Grown += _ => instance.Call("down", 1000);
        Assert.Equal(1, instance.Call("f").AsInt32());
    }

    [Fact]
    public void RefusedGrowthDoesNotCollectGarbageEachTime()
    {
        var store = new WasmStore(new WasmLimits { MaxStoreBytes = 1 << 20 });
        WasmMemory memory = store.CreateMemory(new WasmMemoryType(1));
        int before = GC.CollectionCount(GC.MaxGeneration);
        for (int i = 0; i < 1000; i++)
        {
            Assert.Equal(-1, memory.Grow(16));
        }

        Assert.InRange(GC.CollectionCount(GC.MaxGeneration) - before, 0, 100);
    }

    [Fact]
    public void AnExternalReferenceMayHoldAnotherStoresFunction()
    {
        WasmFunction other = new WasmStore().CreateFunction(() => { });
        var store = new WasmStore();
        WasmFunction identity = store.CreateFunction((object o) => o);
        Assert.Same(other, identity.Invoke(WasmValue.FromExternal(other))[0].AsExternal());
        Assert.Throws<ArgumentException>(() => store.CreateTable(
            new WasmTableType(WasmValueType.FuncRef, 1), WasmValue.FromFunction(other)));
    }

    // In each tier by itself: under Auto the call that finds code hot allocates, once, to have it compiled.
    [Theory]
    [InlineData(WasmExecutionMode.InterpreterOnly)]
    [InlineData(WasmExecutionMode.Eager)]
    public void ALoopOfCallsAndMemoryAccessAllocatesNothing(WasmExecutionMode mode)
    {
        var store = new WasmStore { ExecutionMode = mode };
        int seen = 0;
        var imports = new WasmImports().Add("h", "f", store.CreateFunction(
            new WasmFunctionType([WasmValueType.I32], []), (_, arguments, _) => seen += arguments[0].AsInt32()));
        WasmInstance instance = Wat.Load(
            """
            (module
              (import "h" "f" (func $h (param i32)))
              (memory 1)
              (func $id (param i32) (result i32) local.get 0)
              (func (export "f") (param $n i32)
                (loop $next
                  (i32.store (i32.const 8) (call $id (local.get $n)))
                  (call $h (i32.load (i32.const 8)))
                  (br_if $next (local.tee $n (i32.sub (local.get $n) (i32.const 1)))))))
            """,
            imports,
            store);
        WasmFunction function = instance.GetFunction("f");
        WasmValue[] arguments = [10];
        function.Call(arguments, []);
        arguments[0] = 100_000;

        // The .NET runtime now and then allocates a little on a thread that runs new code. What the loop itself
        // allocated would show in every run, so one run without any is what counts.
        long allocated = long.MaxValue;
        long expected = 55;
        for (int run = 0; run < 10 && allocated != 0; run++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            function.Call(arguments, []);
            allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            expected += 5_000_050_000L;
        }

        Assert.Equal(0, allocated);
        Assert.Equal(unchecked((int)expected), seen);
    }
}

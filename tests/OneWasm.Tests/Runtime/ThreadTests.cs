using System.Diagnostics;
using System.Runtime.CompilerServices;
using RecursiveAI.OneWasm.Text;

namespace RecursiveAI.OneWasm.Tests.Runtime;

// What the proposal's scripts cannot say: real threads under load, what stops a wait, and who pays.
public class ThreadTests
{
    private const string Guest = """
        (module
          (import "m" "m" (memory 1 64 shared))

          ;; A lock at 0 made of compare-exchange, wait and notify (0 free, 1 held, 2 held with sleepers).
          (func $lock (local i32)
            (local.set 0 (i32.atomic.rmw.cmpxchg (i32.const 0) (i32.const 0) (i32.const 1)))
            (if (local.get 0) (then
              (if (i32.ne (local.get 0) (i32.const 2))
                (then (local.set 0 (i32.atomic.rmw.xchg (i32.const 0) (i32.const 2)))))
              (block $taken (loop $again
                (br_if $taken (i32.eqz (local.get 0)))
                (drop (memory.atomic.wait32 (i32.const 0) (i32.const 2) (i64.const -1)))
                (local.set 0 (i32.atomic.rmw.xchg (i32.const 0) (i32.const 2)))
                (br $again))))))
          (func $unlock
            (if (i32.ne (i32.atomic.rmw.sub (i32.const 0) (i32.const 1)) (i32.const 1)) (then
              (i32.atomic.store (i32.const 0) (i32.const 0))
              (drop (memory.atomic.notify (i32.const 0) (i32.const 1))))))

          ;; Every width of counter, and one that only the lock protects.
          (func (export "count") (param $times i32)
            (loop $again
              (drop (i32.atomic.rmw.add (i32.const 8) (i32.const 1)))
              (drop (i64.atomic.rmw.add (i32.const 16) (i64.const 1)))
              (drop (i32.atomic.rmw8.add_u (i32.const 24) (i32.const 1)))
              (drop (i32.atomic.rmw16.add_u (i32.const 26) (i32.const 1)))
              (drop (i64.atomic.rmw32.add_u (i32.const 28) (i64.const 1)))
              (call $lock)
              (i64.store (i32.const 32) (i64.add (i64.load (i32.const 32)) (i64.const 1)))
              (call $unlock)
              (local.set $times (i32.sub (local.get $times) (i32.const 1)))
              (br_if $again (local.get $times))))

          ;; Peterson's lock, which holds only if a thread's store of its flag cannot pass its load of the
          ;; other's: what sequential consistency gives and weaker orders do not. The counter is plain.
          (func (export "peterson") (param $self i32) (param $times i32)
            (local $mine i32) (local $other i32) (local $theirs i32)
            (local.set $other (i32.sub (i32.const 1) (local.get $self)))
            (local.set $mine (i32.add (i32.const 256) (i32.shl (local.get $self) (i32.const 8))))
            (local.set $theirs (i32.add (i32.const 256) (i32.shl (local.get $other) (i32.const 8))))
            (loop $again
              (i32.atomic.store (local.get $mine) (i32.const 1))
              (i32.atomic.store (i32.const 768) (local.get $other))
              (block $enter (loop $spin
                (br_if $enter (i32.eqz (i32.atomic.load (local.get $theirs))))
                (br_if $spin (i32.eq (i32.atomic.load (i32.const 768)) (local.get $other)))))
              (i32.store (i32.const 1024) (i32.add (i32.load (i32.const 1024)) (i32.const 1)))
              (i32.atomic.store (local.get $mine) (i32.const 0))
              (local.set $times (i32.sub (local.get $times) (i32.const 1)))
              (br_if $again (local.get $times))))

          ;; One thread grows and publishes each new end; the others read and write there with plain accesses.
          (func (export "grow") (local $old i32)
            (loop $again
              (local.set $old (memory.grow (i32.const 1)))
              (i32.store (i32.mul (local.get $old) (i32.const 65536)) (local.get $old))
              (i32.atomic.store (i32.const 96) (i32.add (local.get $old) (i32.const 1)))
              (br_if $again (i32.lt_u (local.get $old) (i32.const 63)))))
          (func (export "follow") (result i32) (local $pages i32) (local $bad i32)
            (loop $again
              (local.set $pages (i32.atomic.load (i32.const 96)))
              (if (i32.gt_u (local.get $pages) (i32.const 1)) (then
                (if (i32.ne
                      (i32.load (i32.mul (i32.sub (local.get $pages) (i32.const 1)) (i32.const 65536)))
                      (i32.sub (local.get $pages) (i32.const 1)))
                  (then (local.set $bad (i32.const 1))))
                (i32.store8 (i32.sub (i32.mul (local.get $pages) (i32.const 65536)) (i32.const 1)) (i32.const 1))))
              (br_if $again (i32.lt_u (local.get $pages) (i32.const 64))))
            (local.get $bad))

          (func (export "wait") (param i32 i64) (result i32)
            (memory.atomic.wait32 (local.get 0) (i32.const 0) (local.get 1)))
          (func (export "notify") (param i32 i32) (result i32)
            (memory.atomic.notify (local.get 0) (local.get 1)))
          (func (export "add") (param i32) (result i32) (i32.atomic.rmw.add (local.get 0) (i32.const 1)))
          (func (export "cmpxchg8") (param i32 i32 i32) (result i32)
            (i32.atomic.rmw8.cmpxchg_u (local.get 0) (local.get 1) (local.get 2)))
          (func (export "load") (param i32) (result i32) (i32.load (local.get 0)))
          (func (export "size") (result i32) (memory.size))
          (func (export "grow_by") (param i32) (result i32) (memory.grow (local.get 0))))
        """;

    private static readonly WasmModule Module = WasmModule.Compile(WasmText.ToBinary(Guest));

    private static WasmSharedMemory NewMemory(WasmStore? store = null) =>
        (store ?? new WasmStore()).CreateMemory(new WasmMemoryType(1, 64) { Shared = true }).Shared!;

    private static (WasmInstance Instance, WasmStore Store) Load(WasmSharedMemory memory, WasmLimits? limits = null)
    {
        var store = new WasmStore(limits);
        return (store.Instantiate(Module, new WasmImports().Add("m", "m", store.ImportMemory(memory))), store);
    }

    // Runs the action in its own store on each of the threads, started together, and fails with the first error.
    private static void Parallel(int threads, WasmSharedMemory memory, Action<WasmInstance, int> action)
    {
        using var start = new Barrier(threads);
        var errors = new List<Exception>();
        var running = Enumerable.Range(0, threads).Select(index =>
        {
            (WasmInstance instance, WasmStore store) = Load(memory, new WasmLimits { MaxExecutionTime = TimeSpan.FromMinutes(1) });
            var thread = new Thread(() =>
            {
                start.SignalAndWait();
                try
                {
                    action(instance, index);
                }
                catch (Exception e)
                {
                    lock (errors)
                    {
                        errors.Add(e);
                    }
                }
            });
            thread.Start();
            return thread;
        }).ToList();
        running.ForEach(t => t.Join());
        Assert.Empty(errors);
    }

    [Fact]
    public void TheWorkBudgetEndsAWaitThatNothingElseWould()
    {
        (WasmInstance instance, WasmStore store) = Load(NewMemory(), new WasmLimits { MaxWork = 100_000 });
        WasmLimitException stopped = Assert.Throws<WasmLimitException>(
            () => instance.Call("wait", 128, -1L));
        Assert.Equal(WasmLimitKind.Work, stopped.Kind);
        Assert.Equal(0, store.RemainingWork);
        store.RemainingWork = 1_000;
        Assert.Equal(0, instance.Call("notify", 128, 1).AsInt32());
    }

    [Fact]
    public void CountersAndALockHoldUpUnderSeveralThreads()
    {
        const int Threads = 6;
        const int Times = 20_000;
        WasmSharedMemory memory = NewMemory();
        Parallel(Threads, memory, (instance, _) => instance.Call("count", Times));

        WasmMemory view = new WasmStore().ImportMemory(memory);
        ReadOnlySpan<byte> bytes = view.Span;
        const int Total = Threads * Times;
        Assert.Equal(Total, BitConverter.ToInt32(bytes[8..]));
        Assert.Equal(Total, BitConverter.ToInt64(bytes[16..]));
        Assert.Equal(unchecked((byte)Total), bytes[24]);
        Assert.Equal(unchecked((ushort)Total), BitConverter.ToUInt16(bytes[26..]));
        Assert.Equal(Total, BitConverter.ToInt32(bytes[28..]));
        Assert.Equal(Total, BitConverter.ToInt64(bytes[32..]));
        Assert.Equal(0, memory.WaiterCount);
    }

    [Fact]
    public void AtomicAccessesAreSequentiallyConsistent()
    {
        Assert.SkipWhen(Environment.ProcessorCount < 2, "Needs two processors.");
        const int Times = 300_000;
        WasmSharedMemory memory = NewMemory();
        Parallel(2, memory, (instance, index) => instance.Call("peterson", index, Times));
        Assert.Equal(2 * Times, BitConverter.ToInt32(new WasmStore().ImportMemory(memory).Span[1024..]));
    }

    [Fact]
    public void GrowthIsSeenByThreadsThatLearnOfIt()
    {
        Parallel(4, NewMemory(), (instance, index) =>
        {
            if (index == 0)
            {
                instance.GetFunction("grow").Invoke();
            }
            else
            {
                Assert.Equal(0, instance.Call("follow").AsInt32());
                Assert.Equal(64, instance.Call("size").AsInt32());
            }
        });
    }

    [Fact]
    public void AWaitTimesOutOrIsNotified()
    {
        WasmSharedMemory memory = NewMemory();
        (WasmInstance instance, _) = Load(memory);
        Assert.Equal(2, instance.Call("wait", 100, 0L).AsInt32());
        var clock = Stopwatch.StartNew();
        Assert.Equal(2, instance.Call("wait", 100, 50_000_000L).AsInt32());
        Assert.True(clock.ElapsedMilliseconds >= 45);
        Assert.Equal(0, memory.WaiterCount);

        int result = -1;
        Exception? error = null;
        var waiter = new Thread(() => error = Record.Exception(() => result = instance.Call("wait", 100, long.MaxValue).AsInt32()));
        waiter.Start();
        Assert.True(SpinWait.SpinUntil(() => memory.WaiterCount == 1, TimeSpan.FromSeconds(30)));
        Assert.Equal(0, memory.Notify(104, 1));
        Assert.Equal(1, memory.Notify(100, uint.MaxValue));
        waiter.Join();
        Assert.Null(error);
        Assert.Equal(0, result);
    }

    [Theory]
    [InlineData("terminate")]
    [InlineData("time")]
    [InlineData("checkpoint")]
    public void WhatStopsCodeWakesABlockedThread(string how)
    {
        WasmSharedMemory memory = NewMemory();
        (WasmInstance instance, WasmStore store) = Load(
            memory, how == "time" ? new WasmLimits { MaxExecutionTime = TimeSpan.FromMilliseconds(100) } : null);
        if (how == "checkpoint")
        {
            var clock = Stopwatch.StartNew();
            store.Checkpoint = () =>
            {
                if (clock.ElapsedMilliseconds > 100)
                {
                    throw new TimeoutException();
                }
            };
        }

        // Not a task: what follows an await may run above the blocked call's frames, which keep the memory alive.
        Exception? error = null;
        var call = new Thread(() => error = Record.Exception(() => instance.Call("wait", 100, -1L))) { IsBackground = true };
        call.Start();
        if (how == "terminate")
        {
            Assert.True(SpinWait.SpinUntil(() => memory.WaiterCount == 1, TimeSpan.FromSeconds(30)));
            store.Terminate();
        }

        Assert.True(call.Join(TimeSpan.FromSeconds(30)));
        if (how == "checkpoint")
        {
            Assert.IsType<TimeoutException>(error);
        }
        else
        {
            Assert.Equal(
                how == "time" ? WasmLimitKind.Time : WasmLimitKind.Terminated,
                Assert.IsType<WasmLimitException>(error).Kind);
        }

        Assert.Equal(0, memory.WaiterCount);
    }

    [Fact]
    public void AtomicTrapsAndAHostThatForbidsWaiting()
    {
        (WasmInstance instance, WasmStore store) = Load(NewMemory());
        Assert.Equal(WasmTrapKind.UnalignedAtomic, instance.Trap("add", 2));
        Assert.Equal(WasmTrapKind.MemoryOutOfBounds, instance.Trap("add", 65536));
        Assert.Equal(WasmTrapKind.MemoryOutOfBounds, instance.Trap("wait", 65536, 0L));
        store.CanWait = false;
        Assert.Equal(WasmTrapKind.WaitNotAllowed, instance.Trap("wait", 0, 0L));

        // The expected value of a narrow compare-exchange is wrapped, as the replacement is.
        Assert.Equal(0, instance.Call("cmpxchg8", 3, 0x100, 0x1FF).AsInt32());
        Assert.Equal(0xFF, instance.Call("cmpxchg8", 3, 0, 0).AsInt32());
    }

    [Fact]
    public void AtomicsOnAnUnsharedMemory()
    {
        WasmInstance instance = Wat.Load("""
            (module
              (memory 1)
              (func (export "add") (result i64)
                (drop (i64.atomic.rmw.add (i32.const 65528) (i64.const 5)))
                (i64.atomic.rmw32.cmpxchg_u (i32.const 65532) (i64.const 0x100000000) (i64.const 7)))
              (func (export "load") (result i64) (i64.atomic.load (i32.const 65528)))
              (func (export "notify") (result i32) (memory.atomic.notify (i32.const 0) (i32.const 1)))
              (func (export "wait") (result i32) (memory.atomic.wait32 (i32.const 0) (i32.const 0) (i64.const 0))))
            """);
        Assert.Equal(0, instance.Call("add").AsInt64());
        Assert.Equal(0x7_0000_0005, instance.Call("load").AsInt64());
        Assert.Equal(0, instance.Call("notify").AsInt32());
        Assert.Equal(WasmTrapKind.ExpectedSharedMemory, instance.Trap("wait"));
    }

    [Fact]
    public void EachStorePaysForWhatItAdds()
    {
        var maker = new WasmStore();
        WasmSharedMemory memory = NewMemory(maker);
        long made = maker.AllocatedBytes;
        Assert.InRange(made, 65536, 2 * 65536);

        var limits = new WasmLimits { MaxStoreBytes = 1 << 20 };
        (WasmInstance instance, WasmStore store) = Load(memory, limits);
        long before = store.AllocatedBytes;
        Assert.True(before < 65536);
        Assert.Equal(1, instance.Call("grow_by", 2).AsInt32());
        Assert.InRange(store.AllocatedBytes - before, 2 * 65536, 3 * 65536);
        Assert.Equal(-1, instance.Call("grow_by", 20).AsInt32());
        Assert.Equal(made, maker.AllocatedBytes);
        Assert.Equal(3, memory.PageCount);
    }

    [Fact]
    public void GrowthStopsAtWhatTheStoreMayReserve()
    {
        var store = new WasmStore(new WasmLimits { MaxSharedMemoryReserve = 3 * 65536 });
        var type = new WasmMemoryType(1, 65536) { Shared = true };
        WasmMemory first = store.CreateMemory(type);
        Assert.Equal(-1, first.Grow(4));
        Assert.Equal(1, first.Grow(3));

        // The reservations are used up, so the next one gets only what it starts with.
        WasmMemory second = store.CreateMemory(type);
        Assert.Equal(-1, second.Grow(1));
        Assert.Equal(1, second.PageCount);
        Assert.Throws<InvalidOperationException>(() => second.Buffer);
    }

    [Fact]
    public void OneStoreTakesAtMostHalfOfWhatTheProcessReserves()
    {
        var store = new WasmStore(new WasmLimits { MaxSharedMemoryReserve = long.MaxValue });
        WasmMemory memory = store.CreateMemory(new WasmMemoryType(0, 65536) { Shared = true });
        Assert.Equal(-1, memory.Grow((WasmSharedMemory.MaxProcessReserve / 2 / WasmMemory.PageSize) + 1));
    }

    [Fact]
    public void ASharedMemoryOnlyMatchesASharedImport()
    {
        var store = new WasmStore();
        WasmMemory plain = store.CreateMemory(new WasmMemoryType(1, 64));
        Assert.Throws<WasmLinkException>(() => store.Instantiate(Module, new WasmImports().Add("m", "m", plain)));
        Assert.Throws<ArgumentException>(() => store.CreateMemory(new WasmMemoryType(1) { Shared = true }));
    }
}

// The reservation of the whole process is one number, so this runs with nothing beside it.
[CollectionDefinition(nameof(ProcessReserveTests), DisableParallelization = true)]
[Collection(nameof(ProcessReserveTests))]
public class ProcessReserveTests
{
    [Fact]
    public void StoresShareOneReservationAndCollectedMemoriesGiveItBack()
    {
        long before = WasmSharedMemory.MaxProcessReserve;
        GC.Collect();
        GC.WaitForPendingFinalizers();
        try
        {
            WasmSharedMemory.MaxProcessReserve = 8 * WasmMemory.PageSize;

            UseUp();

            // After a second a refused reservation collects again.
            Thread.Sleep(1100);
            Assert.Equal(0, Make().Grow(4));
        }
        finally
        {
            WasmSharedMemory.MaxProcessReserve = before;
        }
    }

    private static WasmMemory Make() => new WasmStore().CreateMemory(new WasmMemoryType(0, 64) { Shared = true });

    // Each store may take half, so two of them use it up. Apart, so that nothing keeps the memories afterwards.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void UseUp()
    {
        WasmMemory[] held = [Make(), Make(), Make()];
        Assert.Equal([0L, 0L, -1L], held.Select(m => m.Grow(4)));
    }
}

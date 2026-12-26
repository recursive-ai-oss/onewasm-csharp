using System.Text;
using RecursiveAI.OneWasm.Tests.Compiled;
using RecursiveAI.OneWasm.Text;

namespace RecursiveAI.OneWasm.Tests.Runtime;

// A growth may leave room to grow into after a memory, in the same array. Nothing may see or reach that room.
public class MemoryGrowthTests
{
    private const int Page = WasmMemory.PageSize;

    private static readonly (string Name, int Width, string Body)[] Accesses = MakeAccesses();

    private static (string, int, string)[] MakeAccesses()
    {
        var accesses = new List<(string, int, string)>();
        foreach ((string op, int width) in (ReadOnlySpan<(string, int)>)
            [
                ("i32.load", 4), ("i64.load", 8), ("f32.load", 4), ("f64.load", 8), ("i32.load8_s", 1), ("i32.load8_u", 1),
                ("i32.load16_s", 2), ("i32.load16_u", 2), ("i64.load8_s", 1), ("i64.load8_u", 1), ("i64.load16_s", 2),
                ("i64.load16_u", 2), ("i64.load32_s", 4), ("i64.load32_u", 4), ("v128.load", 16), ("v128.load8x8_s", 8),
                ("v128.load8x8_u", 8), ("v128.load16x4_s", 8), ("v128.load16x4_u", 8), ("v128.load32x2_s", 8),
                ("v128.load32x2_u", 8), ("v128.load8_splat", 1), ("v128.load16_splat", 2), ("v128.load32_splat", 4),
                ("v128.load64_splat", 8), ("v128.load32_zero", 4), ("v128.load64_zero", 8), ("i32.atomic.load", 4),
            ])
        {
            accesses.Add((op, width, $"(drop ({op} (local.get 0)))"));
        }

        foreach ((string op, int width, string type) in (ReadOnlySpan<(string, int, string)>)
            [
                ("i32.store", 4, "i32"), ("i64.store", 8, "i64"), ("f32.store", 4, "f32"), ("f64.store", 8, "f64"),
                ("i32.store8", 1, "i32"), ("i32.store16", 2, "i32"), ("i64.store8", 1, "i64"), ("i64.store16", 2, "i64"),
                ("i64.store32", 4, "i64"),
            ])
        {
            accesses.Add((op, width, $"({op} (local.get 0) ({type}.const 0))"));
        }

        accesses.Add(("v128.store", 16, "(v128.store (local.get 0) (v128.const i64x2 0 0))"));
        foreach (int bits in (ReadOnlySpan<int>)[8, 16, 32, 64])
        {
            accesses.Add(($"v128.load{bits}_lane", bits / 8, $"(drop (v128.load{bits}_lane 0 (local.get 0) (v128.const i64x2 0 0)))"));
            accesses.Add(($"v128.store{bits}_lane", bits / 8, $"(v128.store{bits}_lane 0 (local.get 0) (v128.const i64x2 0 0))"));
        }

        accesses.Add(("memory.fill", 100, "(memory.fill (local.get 0) (i32.const 0) (i32.const 100))"));
        accesses.Add(("memory.copy to", 100, "(memory.copy (local.get 0) (i32.const 0) (i32.const 100))"));
        accesses.Add(("memory.copy from", 100, "(memory.copy (i32.const 0) (local.get 0) (i32.const 100))"));
        accesses.Add(("memory.init", 8, "(memory.init $d (local.get 0) (i32.const 0) (i32.const 8))"));
        return [.. accesses];
    }

    private static WasmStore Store(WasmExecutionMode mode, WasmLimits? limits = null) =>
        new(limits) { ExecutionMode = mode, CompileInBackground = false };

    // Twice grown, so that there is room after the memory: the first growth leaves none.
    private static WasmMemory GrowWithRoom(WasmMemory memory)
    {
        memory.Grow(1);
        memory.Grow(1);
        Assert.True(memory.Bytes.Length > memory.Size);
        return memory;
    }

    [Theory]
    [InlineData(WasmExecutionMode.InterpreterOnly)]
    [InlineData(WasmExecutionMode.Eager)]
    public void EveryAccessEndsAtTheMemorysSizeAndNotTheArrays(WasmExecutionMode mode)
    {
        var text = new StringBuilder("(module (memory (export \"m\") 16) (data $d \"\\00\\00\\00\\00\\00\\00\\00\\00\")");
        for (int i = 0; i < Accesses.Length; i++)
        {
            text.Append($" (func (export \"a{i}\") (param i32) {Accesses[i].Body})");
        }

        WasmInstance instance = Wat.Load(text.Append(')').ToString(), store: Store(mode));
        WasmMemory memory = GrowWithRoom(instance.GetMemory("m"));
        int size = memory.Size;
        for (int i = 0; i < Accesses.Length; i++)
        {
            (string name, int width, _) = Accesses[i];
            instance.Call($"a{i}", size - width);
            foreach (int address in (ReadOnlySpan<int>)[size - width + 1, size, memory.Bytes.Length - width])
            {
                // Atomic accesses trap first for an address that is not aligned.
                if (!name.Contains("atomic") || address % width == 0)
                {
                    Assert.True(instance.Trap($"a{i}", address) == WasmTrapKind.MemoryOutOfBounds, $"{name} at {address}");
                }
            }

            Assert.Equal(mode == WasmExecutionMode.Eager && !name.Contains("atomic"), instance.GetFunction($"a{i}").Compiled is not null);
        }

        Assert.Equal(-1, memory.Bytes.AsSpan(size).IndexOfAnyExcept((byte)0));
        Assert.Equal(size, memory.Span.Length);
        Assert.Equal(size, memory.Buffer.Length);
    }

    // After each way a function can find its memory grown, it writes and reads at the new end.
    private const string Growing = """
        (module
          (import "h" "grow" (func $host))
          (import "h" "read" (func $read))
          (memory (export "m") 8)
          (table funcref (elem $grower))
          (tag $e)
          (func $grower (export "grower") (drop (memory.grow (i32.const 1))))
          (func $throws (drop (memory.grow (i32.const 1))) (throw $e))
          (func (export "own") (result i32) (i32.store (i32.const 0) (i32.const 1))
            (drop (memory.grow (i32.const 1))) END)
          (func (export "call") (result i32) (i32.store (i32.const 0) (i32.const 1)) (call $grower) END)
          (func (export "indirect") (result i32) (i32.store (i32.const 0) (i32.const 1)) (call_indirect (i32.const 0)) END)
          (func (export "host") (result i32) (i32.store (i32.const 0) (i32.const 1)) (call $host) END)
          (func (export "read") (result i32) (drop (memory.grow (i32.const 1)))
            (i32.store (i32.const 0) (i32.const 1)) (call $read) END)
          (func (export "catch") (result i32) (i32.store (i32.const 0) (i32.const 1))
            (block $h (try_table (catch $e $h) (call $throws))) END)
          (func (export "loop") (result i32) (local $n i32) (local $sum i32)
            (loop $again
              (drop (memory.grow (i32.const 1)))
              (i32.store (i32.sub (i32.shl (memory.size) (i32.const 16)) (i32.const 4)) (i32.const 77))
              (local.set $sum (i32.add (local.get $sum) (i32.load (i32.sub (i32.shl (memory.size) (i32.const 16)) (i32.const 4)))))
              (br_if $again (i32.lt_u (local.tee $n (i32.add (local.get $n) (i32.const 1))) (i32.const 30))))
            (i32.div_u (local.get $sum) (i32.const 30))))
        """;

    private const string End = """
        (i32.store (i32.sub (i32.shl (memory.size) (i32.const 16)) (i32.const 4)) (i32.const 77))
        (i32.load (i32.sub (i32.shl (memory.size) (i32.const 16)) (i32.const 4)))
        """;

    public static TheoryData<string, bool> Ways()
    {
        var data = new TheoryData<string, bool>();
        foreach (string way in (ReadOnlySpan<string>)["own", "call", "indirect", "host", "read", "catch", "loop", "other"])
        {
            data.Add(way, false);
            data.Add(way, true);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Ways))]
    public void CodeSeesTheMemoryAsItIsNow(string way, bool atLoops)
    {
        foreach (WasmExecutionMode mode in (ReadOnlySpan<WasmExecutionMode>)[WasmExecutionMode.InterpreterOnly, atLoops ? WasmExecutionMode.Auto : WasmExecutionMode.Eager])
        {
            WasmStore store = Store(mode);
            if (mode == WasmExecutionMode.Auto)
            {
                store.CallThreshold = int.MaxValue;
                store.CompileLoopsAtOnce = true;
            }

            WasmMemory memory = null!;
            WasmInstance instance = Wat.Load(
                Growing.Replace("END", End),
                new WasmImports()
                    .Add("h", "grow", store.CreateFunction(() => { memory.Grow(1); }))
                    .Add("h", "read", store.CreateFunction(() => { _ = memory.Buffer; })),
                store);
            memory = instance.GetMemory("m");

            // A second instance over the same memory, growing it through the first.
            WasmInstance other = Wat.Load(
                "(module (import \"a\" \"m\" (memory 8)) (import \"a\" \"grower\" (func $grower))"
                    + " (func (export \"other\") (result i32) (i32.store (i32.const 0) (i32.const 1)) (call $grower) " + End + "))",
                new WasmImports().Add("a", "m", memory).Add("a", "grower", instance.GetFunction("grower")),
                store);
            WasmFunction function = (way == "other" ? other : instance).GetFunction(way);
            for (int i = 0; i < 40; i++)
            {
                Assert.Equal(77, function.Invoke()[0].AsInt32());
                Assert.Equal(77, memory.Span[^4]);
            }

            // Without a loop a function called often enough is compiled only from its calls.
            if (mode == WasmExecutionMode.Eager)
            {
                Assert.NotNull(function.Compiled);
            }
        }
    }

    [Fact]
    public void ReadingTheArrayCopiesItOutAndPutsOffLaterRoom()
    {
        var store = new WasmStore();
        WasmMemory memory = Wat.Load("(module (memory (export \"m\") 16))", store: store).GetMemory("m");
        GrowWithRoom(memory).Span[^1] = 7;
        Span<byte> before = memory.Span;
        byte[] array = memory.Buffer;
        Assert.Equal(18 * Page, array.Length);
        Assert.Equal(7, array[^1]);
        Assert.False(before.Overlaps(array));
        Assert.Same(array, memory.Buffer);

        // One growth exact after that read, and twice as long a wait after a copy.
        memory.Grow(1);
        Assert.Equal(memory.Size, memory.Bytes.Length);
        memory.Grow(1);
        Assert.Equal(memory.Size, memory.Bytes.Length);
        memory.Grow(1);
        Assert.True(memory.Bytes.Length > memory.Size);

        // What was in the memory is there, and what is new is zero.
        memory.Span[18 * Page - 1] = 7;
        memory.Span[^1] = 9;
        int size = memory.Size;
        memory.Grow(1);
        Assert.Equal(7, memory.Span[18 * Page - 1]);
        Assert.Equal(9, memory.Span[size - 1]);
        Assert.Equal(-1, memory.Span[size..].IndexOfAnyExcept((byte)0));
    }

    [Fact]
    public void RoomIsChargedAndNeverCostsAGrowth()
    {
        var limits = new WasmLimits { MaxStoreBytes = 32 << 20 };
        const string Module = "(module (memory (export \"m\") 8))";
        var store = new WasmStore(limits);
        WasmMemory memory = Wat.Load(Module, store: store).GetMemory("m");
        long others = store.AllocatedBytes - memory.Bytes.Length;
        bool roomy = false;
        while (memory.Grow(1) >= 0)
        {
            Assert.Equal(others + memory.Bytes.Length, store.AllocatedBytes);
            Assert.True(store.AllocatedBytes <= limits.MaxStoreBytes);
            roomy |= memory.Bytes.Length > memory.Size;
        }

        Assert.True(roomy);
        long pages = memory.PageCount;
        WasmMemory atOnce = Wat.Load(Module, store: new WasmStore(limits)).GetMemory("m");
        Assert.Equal(8, atOnce.Grow(pages - 8));
        Assert.Equal(-1, atOnce.Grow(1));
    }

    // A watchdog may read the array while code, or a growth, is in the middle of using it.
    [Theory]
    [InlineData(WasmExecutionMode.InterpreterOnly)]
    [InlineData(WasmExecutionMode.Eager)]
    public void ReadingTheArrayInCheckpointMovesNothing(WasmExecutionMode mode)
    {
        WasmStore store = Store(mode);
        WasmInstance instance = Wat.Load(
            """
            (module (memory (export "m") 16)
              (func (export "g") (drop (memory.grow (i32.const 1))))
              (func (export "w") (local $i i32)
                (loop $l (i32.store8 (local.get $i) (i32.const 1))
                  (br_if $l (i32.lt_u (local.tee $i (i32.add (local.get $i) (i32.const 1))) (i32.const 500)))))
              (func (export "f") (memory.fill (i32.const 0) (i32.const 2) (i32.const 1000000))))
            """,
            store: store);
        WasmMemory memory = GrowWithRoom(instance.GetMemory("m"));
        // A call at almost every turn of the loop, each of which copies the whole memory: the loop is kept short.
        store.CheckpointInterval = 1;
        int reads = 0;
        store.Checkpoint = () =>
        {
            reads++;
            Assert.Equal(memory.Span.Length, memory.Buffer.Length);
        };
        byte[] array = memory.Bytes;
        instance.Call("w");
        Assert.Equal(500, memory.Span.Count((byte)1));
        instance.Call("f");
        Assert.Equal(1000000, memory.Span.Count((byte)2));
        instance.Call("g");
        Assert.Same(array, memory.Bytes);
        Assert.Equal(19 * Page, memory.Size);
        Assert.NotEqual(0, reads);
    }

    // The first read since a growth, of a large memory, looks for a stop alike with room after the memory and without.
    [Fact]
    public void ReadingTheArrayLooksForAStopAlikeWithRoomAndWithout()
    {
        var looks = new List<int>();
        foreach (long limit in (ReadOnlySpan<long>)[2048L * Page, 1002L * Page])
        {
            var store = new WasmStore(new WasmLimits { MaxStoreBytes = limit });
            WasmMemory memory = store.CreateMemory(new WasmMemoryType(1000, null));
            int calls = 0;
            store.Checkpoint = () => calls++;
            memory.Grow(1);
            memory.Grow(1);
            Assert.Equal(limit > 1002L * Page, memory.Bytes.Length > memory.Size);
            calls = 0;
            _ = memory.Buffer;
            looks.Add(calls);
            _ = memory.Buffer;
            Assert.Equal(looks[^1], calls);
        }

        Assert.NotEqual(0, looks[0]);
        Assert.Equal(looks[0], looks[1]);
    }

    [Theory]
    [InlineData("interpreted")]
    [InlineData("compiled")]
    [InlineData("host")]
    public void AStoppedGrowthLeavesTheMemoryAsItWas(string by)
    {
        // Both a growth that copies and one into room that is there.
        foreach (bool inPlace in (ReadOnlySpan<bool>)[false, true])
        {
            WasmStore store = Store(by == "compiled" ? WasmExecutionMode.Eager : WasmExecutionMode.InterpreterOnly);
            WasmInstance instance = Wat.Load("(module (memory (export \"m\") 1600) (func (export \"g\") (param i32) (result i32) (memory.grow (local.get 0))))", store: store);
            WasmMemory memory = instance.GetMemory("m");
            GrowWithRoom(memory);
            instance.Call("g", 0);
            if (!inPlace)
            {
                _ = memory.Buffer;
            }

            memory.Span[^1] = 5;
            int delta = inPlace ? (memory.Bytes.Length - memory.Size) / Page : 100;
            Assert.Equal(inPlace, memory.Size + (delta * Page) <= memory.Bytes.Length);
            (byte[] bytes, int size, long charged) = (memory.Bytes, memory.Size, store.AllocatedBytes);
            int looks = 0;
            store.Checkpoint = () =>
            {
                if (++looks == 3)
                {
                    throw new TimeoutException();
                }
            };
            void Grow() => _ = by == "host" ? memory.Grow(delta) : instance.Call("g", delta).AsInt32();
            Assert.Throws<TimeoutException>(Grow);
            Assert.Same(bytes, memory.Bytes);
            Assert.Equal(size, memory.Size);
            Assert.Equal(charged, store.AllocatedBytes);
            Assert.Equal(-1, memory.Bytes.AsSpan(size).IndexOfAnyExcept((byte)0));

            store.Checkpoint = null;
            Grow();
            Assert.Equal(size + (delta * Page), memory.Size);
            Assert.Equal(5, memory.Span[size - 1]);
            Assert.Equal(-1, memory.Span[size..].IndexOfAnyExcept((byte)0));
        }
    }

    [Theory]
    [InlineData(WasmExecutionMode.InterpreterOnly)]
    [InlineData(WasmExecutionMode.Eager)]
    public void GrowthCostsItsSizeInWorkWhetherItCopiesOrNot(WasmExecutionMode mode)
    {
        const string Module = "(module (memory (export \"m\") 64) (func (export \"g\") (result i32) (memory.grow (i32.const 1))))";
        var costs = new List<long>();
        foreach (bool read in (ReadOnlySpan<bool>)[false, true])
        {
            WasmStore store = Store(mode);
            WasmInstance instance = Wat.Load(Module, store: store);
            for (int i = 0; i < 4; i++)
            {
                store.RemainingWork = 1_000_000;
                instance.Call("g");
                costs.Add(1_000_000 - store.RemainingWork);
                if (read)
                {
                    _ = instance.GetMemory("m").Buffer;
                }
            }
        }

        Assert.Equal(costs.Take(4), costs.Skip(4));
        Assert.InRange(costs[0], 65 * 1024, (65 * 1024) + 8);

        // A budget that does not cover the growth ends before anything is made for it.
        WasmStore poor = Store(mode);
        WasmInstance refused = Wat.Load(Module, store: poor);
        long charged = poor.AllocatedBytes;
        poor.RemainingWork = 1000;
        Assert.Equal(WasmLimitKind.Work, Assert.Throws<WasmLimitException>(() => refused.Call("g")).Kind);
        Assert.Equal(64, refused.GetMemory("m").PageCount);
        Assert.InRange(poor.AllocatedBytes - charged, 0, 64 << 10);
    }

    internal const string HeapVariable = "ONEWASM_GROW_PAST_HEAP";

    // The worker of the test below: a module that asks again and again for more than the heap can give.
    internal static string GrowPastTheHeap()
    {
        var ends = new List<string>();
        foreach (WasmExecutionMode mode in (ReadOnlySpan<WasmExecutionMode>)[WasmExecutionMode.InterpreterOnly, WasmExecutionMode.Eager])
        {
            WasmStore store = Store(mode, new WasmLimits { MaxWork = 20_000_000, MaxExecutionTime = TimeSpan.FromSeconds(10) });
            WasmInstance instance = Wat.Load(
                """
                (module (memory 1) (global $failed (export "failed") (mut i32) (i32.const 0))
                  (func (export "g")
                    (loop $l
                      (if (i32.eq (memory.grow (i32.const 16000)) (i32.const -1))
                        (then (global.set $failed (i32.add (global.get $failed) (i32.const 1)))))
                      (br $l))))
                """,
                store: store);
            WasmLimitException end = Assert.Throws<WasmLimitException>(() => instance.Call("g"));
            ends.Add($"{end.Kind} {instance.GetGlobal("failed").Value.AsInt32()}");
        }

        return string.Join(", ", ends);
    }

    // The heap's limit is set for a whole process, so this runs in one of its own.
    [Fact]
    public void AGrowthTheHeapRefusesCostsItsWork()
    {
        (string? output, string errors) = StackCases.Apart((HeapVariable, "1"), ("DOTNET_GCHeapHardLimit", "0x10000000"));
        Assert.True(output == "Work 1, Work 1", $"{output}{errors}");
    }

    [Fact]
    public void CheckpointCannotGrowAMemory()
    {
        var store = new WasmStore();
        WasmMemory memory = GrowWithRoom(store.CreateMemory(new WasmMemoryType(1600, null)));
        int size = memory.Size;
        int refused = 0;
        store.Checkpoint = () =>
        {
            Assert.Throws<InvalidOperationException>(() => memory.Grow(1));
            refused++;
        };
        memory.Grow(1);
        Assert.NotEqual(0, refused);
        Assert.Equal(size + Page, memory.Size);
        Assert.Equal(-1, memory.Bytes.AsSpan(memory.Size).IndexOfAnyExcept((byte)0));
    }
}

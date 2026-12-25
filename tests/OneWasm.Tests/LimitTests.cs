using System.Runtime.CompilerServices;
using RecursiveAI.OneWasm.Tests.Validation;

namespace RecursiveAI.OneWasm.Tests;

/// <summary>What bounds the memory a hostile module can make the process use.</summary>
public class LimitTests
{
    // Section id, the most it may declare, and the fewest bytes an item takes.
    [Theory]
    [InlineData(2, 1_000_000, 4)] // imports
    [InlineData(4, 100_000, 3)] // tables
    [InlineData(6, 1_000_000, 4)] // globals
    [InlineData(7, 1_000_000, 3)] // exports
    [InlineData(9, 10_000_000, 3)] // element segments
    [InlineData(11, 100_000, 2)] // data segments
    [InlineData(13, 1_000_000, 2)] // tags
    public void ACountPastItsLimitIsRefused(byte section, int limit, int size)
    {
        byte[] content = [.. Wasm.Leb((uint)limit + 1), .. new byte[(limit + 1) * size]];
        var error = Assert.Throws<WasmLimitException>(() => WasmModule.Compile(Wasm.Module(Wasm.Section(section, content))));
        Assert.Equal(WasmLimitKind.Definitions, error.Kind);
    }

    [Fact]
    public void AFunctionBodyHasAMaximumSize()
    {
        // No locals, then nop instructions and the end.
        static byte[] Body(int size)
        {
            var body = new byte[size];
            body.AsSpan(1).Fill(0x01);
            body[^1] = 0x0B;
            return Wasm.WithBody([], [], body);
        }

        WasmModule.Compile(Body(7_654_321));
        var error = Assert.Throws<WasmLimitException>(() => WasmModule.Compile(Body(7_654_322)));
        Assert.Equal(WasmLimitKind.Definitions, error.Kind);

        // The same when the module is compiled as its bytes arrive.
        var compiler = new WasmStreamingCompiler();
        compiler.Append(Body(7_654_322));
        error = Assert.Throws<WasmLimitException>(() => compiler.FinishAsync().GetAwaiter().GetResult());
        Assert.Equal(WasmLimitKind.Definitions, error.Kind);
    }

    [Fact]
    public void TranslationIsRefusedBeforeItIsMade()
    {
        // A million one-byte instructions: local.get 0, i32.eqz over and over, drop.
        byte[] body = [0, 0x20, 0, .. Enumerable.Repeat((byte)0x45, 1_000_000), 0x1A, 0x0B];
        var store = new WasmStore(WasmLimits.Default with { MaxStoreBytes = 12 << 20 })
        {
            ExecutionMode = WasmExecutionMode.InterpreterOnly,
        };
        WasmModule module = WasmModule.Compile(Wasm.Module(
            Wasm.Section(1, 1, 0x60, 1, Wasm.I32, 0),
            Wasm.Section(3, 1, 0),
            Wasm.Section(7, 1, 1, (byte)'f', 0, 0),
            Wasm.Section(10, [1, .. Wasm.Leb((uint)body.Length), .. body])));
        WasmFunction function = store.Instantiate(module).GetFunction("f");

        long before = GC.GetAllocatedBytesForCurrentThread();
        var error = Assert.Throws<WasmLimitException>(() => function.Invoke(WasmValue.FromInt32(0)));
        Assert.Equal(WasmLimitKind.Memory, error.Kind);
        Assert.True(GC.GetAllocatedBytesForCurrentThread() - before < 4 << 20);
    }

    [Fact]
    public void EmptyElementSegmentsTakeLittle()
    {
        const int Count = 100_000;

        // Passive segments of function indices, each with none.
        byte[] content = [.. Wasm.Leb(Count), .. Enumerable.Range(0, Count).SelectMany(_ => new byte[] { 1, 0, 0 })];
        byte[] bytes = Wasm.Module(Wasm.Section(9, content));

        long before = GC.GetAllocatedBytesForCurrentThread();
        WasmModule module = WasmModule.Compile(bytes);
        Assert.True(GC.GetAllocatedBytesForCurrentThread() - before < bytes.Length + (32 * Count));
        new WasmStore().Instantiate(module);
    }

    [Fact]
    public void ReplacedMemoryArraysAreCollectedDuringGrowth()
    {
        // Half the limit is 128 MiB, and the memory starts at 32 MiB.
        var store = new WasmStore(WasmLimits.Default with { MaxStoreBytes = 256 << 20 });
        WasmMemory memory = store.CreateMemory(new WasmMemoryType(512, null));
        WeakReference first = Watch(memory);
        for (int i = 0; i < 6; i++)
        {
            Assert.NotEqual(-1, memory.Grow(1));

            // Taken each time, so that each growth makes an array of the new size.
            _ = Watch(memory);
        }

        Assert.False(first.IsAlive);
    }

    // Apart, so that no local of the test keeps the array alive.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference Watch(WasmMemory memory) => new(memory.Buffer);
}

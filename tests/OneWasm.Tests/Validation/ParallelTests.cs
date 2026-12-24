using RecursiveAI.OneWasm.Binary;
using RecursiveAI.OneWasm.Validation;

namespace RecursiveAI.OneWasm.Tests.Validation;

/// <summary>Validating on several threads gives what validating on one does.</summary>
public sealed class ParallelTests
{
    // Function bodies that are fine, invalid in two different ways, and over a limit.
    private static readonly byte[] Good = [0, 0x41, 0, 0x1A, 0x0B];
    private static readonly byte[] NoOperand = [0, 0x1A, 0x0B];
    private static readonly byte[] NoLocal = [0, 0x20, 9, 0x1A, 0x0B];
    private static readonly byte[] TooManyLocals = [1, 0xC0, 0x84, 0x3D, Wasm.I32, 0x0B];

    private static byte[] Module(int functions, params (int At, byte[] Body)[] others)
    {
        var bodies = Enumerable.Repeat(Good, functions).ToArray();
        foreach ((int at, byte[] body) in others)
        {
            bodies[at] = body;
        }

        return Wasm.Module(
            Wasm.Section(1, 1, 0x60, 0, 0),
            Wasm.Section(3, [.. Wasm.Leb((uint)functions), .. new byte[functions]]),
            Wasm.Section(10, [.. Wasm.Leb((uint)functions), .. bodies.SelectMany(b => (byte[])[.. Wasm.Leb((uint)b.Length), .. b])]));
    }

    private static Exception? Error(byte[] module, int threads) => Record.Exception(() =>
        ModuleValidator.Validate(
            ModuleParser.Parse(module, WasmLimits.Default, TestContext.Current.CancellationToken), threads, chunkBytes: 32, TestContext.Current.CancellationToken));

    [Fact]
    public void TheFirstFailingFunctionByPositionIsReported()
    {
        byte[][] modules =
        [
            Module(2000),
            Module(2000, (700, NoOperand), (701, NoLocal), (1500, NoLocal)),
            Module(2000, (700, NoLocal), (1500, NoOperand)),
            Module(2000, (900, TooManyLocals), (1900, NoOperand)),
            Module(2000, (100, NoOperand), (900, TooManyLocals)),
        ];
        foreach (byte[] module in modules)
        {
            Exception? expected = Error(module, 1);
            for (int run = 0; run < 50; run++)
            {
                Exception? actual = Error(module, 4);
                Assert.Equal(expected?.GetType(), actual?.GetType());
                Assert.Equal(expected?.Message, actual?.Message);
                Assert.Equal((expected as WasmCompileException)?.Offset, (actual as WasmCompileException)?.Offset);
            }
        }

        Assert.Null(Error(modules[0], 4));
        Assert.IsType<WasmLimitException>(Error(modules[3], 4));
    }

    [Fact]
    public void ALargeModuleCompilesAndStopsWhenCancelled()
    {
        byte[] large = Module(100_000);
        Assert.True(large.Length > 256 << 10);
        Assert.True(WasmModule.Validate(large));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => ModuleValidator.Validate(
            ModuleParser.Parse(large, WasmLimits.Default, TestContext.Current.CancellationToken), 4, 1024, cancelled.Token));
    }
}

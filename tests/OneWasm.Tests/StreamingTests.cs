using System.Runtime.CompilerServices;
using RecursiveAI.OneWasm.Tests.Validation;
using RecursiveAI.OneWasm.Text;

#pragma warning disable xUnit1051 // Where no token is passed, having none is what is tested.

namespace RecursiveAI.OneWasm.Tests;

/// <summary>Compiling a module in pieces gives what compiling it whole gives.</summary>
public sealed class StreamingTests
{
    // Every kind of section: types, imports, functions, a table, a memory, a tag, globals, exports, a start
    // function, elements, a data count, code and data, with two custom sections added.
    private static readonly byte[] Everything =
    [
        .. WasmText.ToBinary("""
            (module
              (type $t (func (param i32) (result i32)))
              (import "env" "f" (func $f (type $t)))
              (table 4 funcref)
              (memory 1)
              (tag $e (param i32))
              (global $g (mut i32) (i32.const 7))
              (export "main" (func $main))
              (start $init)
              (elem (i32.const 0) $f $main)
              (func $main (type $t)
                (memory.init 0 (i32.const 0) (i32.const 0) (i32.const 4))
                (local.get 0) (call $f) (i32.const 1) (call_indirect (type $t)))
              (func $init (global.set $g (i32.const 100000)) (drop (ref.func $f)))
              (func (result i64) (i64.const -1234567890123))
              (data "passive data")
              (data (i32.const 16) "active data"))
            """),
        .. Wasm.Section(0, 4, (byte)'n', (byte)'o', (byte)'t', (byte)'e', 1, 2, 3),
        .. Wasm.Section(0, 0),
    ];

    private static readonly WasmLimits Small = WasmLimits.Default with { MaxModuleSize = 1 << 20 };

    private static string Describe(Func<WasmModule> compile)
    {
        try
        {
            WasmModule module = compile();
            return string.Join(
                '|',
                [
                    Convert.ToHexString(module.Data.Bytes),
                    string.Join(';', module.Imports),
                    string.Join(';', module.Exports),
                    string.Join(';', module.CustomSections.Select(c => c.Name + Convert.ToHexString(c.Data.Span))),
                    string.Join(';', module.Data.Bodies),
                ]);
        }
        catch (WasmCompileException e)
        {
            return $"compile {e.Offset} {e.Message}";
        }
        catch (WasmLimitException e)
        {
            return $"limit {e.Kind} {e.Message}";
        }
    }

    private static (string Outcome, bool Whole) Streamed(byte[] module, IEnumerable<int> cuts, WasmLimits? limits = null)
    {
        var compiler = new WasmStreamingCompiler(limits ?? Small);
        int at = 0;
        foreach (int cut in cuts.Append(module.Length))
        {
            compiler.Append(module.AsSpan(at, cut - at));
            at = cut;
        }

        string outcome = Describe(() => compiler.FinishAsync().GetAwaiter().GetResult());
        return (outcome, compiler.CompiledWhole);
    }

    private static IEnumerable<int> Every(int length, int step)
    {
        for (int i = step; i < length; i += step)
        {
            yield return i;
        }
    }

    private static string Whole(byte[] module, WasmLimits? limits = null) => Describe(() => WasmModule.Compile(module, limits ?? Small));

    [Fact]
    public void ACutAnywhereGivesTheSameModuleAsItArrives()
    {
        string expected = Whole(Everything);
        Assert.DoesNotContain("compile ", expected);
        for (int cut = 0; cut <= Everything.Length; cut++)
        {
            Assert.Equal((expected, false), Streamed(Everything, [cut]));
        }

        foreach (int step in new[] { 1, 2, 3, 7, 64 })
        {
            Assert.Equal((expected, false), Streamed(Everything, Every(Everything.Length, step)));
        }
    }

    [Fact]
    public void SeveralMemoriesAndWideAddressesStreamAsTheyCompileWhole()
    {
        byte[] module = WasmText.ToBinary("""
            (module
              (import "env" "m" (memory i64 1 2 shared))
              (memory 1)
              (memory i64 1 0x1_0000_0000)
              (table i64 1 funcref)
              (elem (i64.const 0) $f)
              (data (memory 2) (i64.const 8) "wide")
              (func $f (i32.store 1 (i32.const 0) (i32.load 2 offset=0x1_0000_0000 (i64.const 0)))))
            """);
        string expected = Whole(module);
        Assert.DoesNotContain("compile ", expected);
        for (int cut = 0; cut <= module.Length; cut++)
        {
            Assert.Equal(expected, Streamed(module, [cut]).Outcome);
        }

        for (int at = 8; at < module.Length; at++)
        {
            byte[] changed = [.. module];
            changed[at] ^= 0x44;
            Assert.Equal(Whole(changed), Streamed(changed, Every(changed.Length, 3)).Outcome);
        }
    }

    [Fact]
    public void ATruncatedModuleGetsTheSameError()
    {
        for (int length = 0; length < Everything.Length; length++)
        {
            byte[] module = Everything[..length];
            Assert.Equal(Whole(module), Streamed(module, Every(length, 1)).Outcome);
        }
    }

    [Fact]
    public void AChangedByteGetsTheSameOutcome()
    {
        for (int at = 0; at < Everything.Length; at++)
        {
            foreach (byte value in new byte[] { 0, 1, 0x0B, 0x7F, 0x80, 0xFF })
            {
                byte[] module = [.. Everything];
                module[at] = value;
                Assert.Equal(Whole(module), Streamed(module, Every(module.Length, 5)).Outcome);
            }
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4096)]
    [InlineData(100_000)]
    public void ALargeModuleIsValidatedAsItArrives(int step)
    {
        // Enough code for several threads, with and without bad functions.
        byte[] good = [0, .. Enumerable.Repeat((byte[])[0x41, 0, 0x1A], 40).SelectMany(b => b), 0x0B];
        foreach (int[] bad in new int[][] { [], [1500, 2900], [0] })
        {
            var bodies = Enumerable.Repeat(good, 3000).ToArray();
            foreach (int at in bad)
            {
                bodies[at] = [0, 0x1A, 0x0B];
            }

            byte[] module = Wasm.Module(
                Wasm.Section(1, 1, 0x60, 0, 0),
                Wasm.Section(3, [.. Wasm.Leb(3000), .. new byte[3000]]),
                Wasm.Section(10, [.. Wasm.Leb(3000), .. bodies.SelectMany(b => (byte[])[.. Wasm.Leb((uint)b.Length), .. b])]));
            (string outcome, bool whole) = Streamed(module, Every(module.Length, step));
            Assert.Equal(Whole(module), outcome);
            Assert.Equal(bad.Length > 0, whole);
        }
    }

    [Fact]
    public async Task TooLargeEndsAtOnceAndStopsTheReading()
    {
        var limits = WasmLimits.Default with { MaxModuleSize = 100 };
        var compiler = new WasmStreamingCompiler(limits);
        Assert.True(compiler.Append(new byte[100]));
        Assert.False(compiler.Append(new byte[1]));
        var error = await Assert.ThrowsAsync<WasmLimitException>(() => compiler.FinishAsync());
        Assert.Equal(Whole(new byte[101], limits), $"limit {error.Kind} {error.Message}");

        var stream = new MemoryStream(new byte[1 << 20]);
        await Assert.ThrowsAsync<WasmLimitException>(
            () => WasmModule.CompileAsync(stream, limits, TestContext.Current.CancellationToken));
        Assert.True(stream.Position < stream.Length);
    }

    private static async IAsyncEnumerable<ReadOnlyMemory<byte>> Source(
        int failAt, Action? midway, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        // One buffer for every piece, as a reader would have.
        byte[] buffer = new byte[16];
        for (int at = 0; at < Everything.Length; at += buffer.Length)
        {
            if (at >= failAt)
            {
                throw new IOException("gone");
            }

            if (at >= Everything.Length / 2)
            {
                midway?.Invoke();
            }

            await Task.Delay(1, cancellationToken);
            int count = Math.Min(buffer.Length, Everything.Length - at);
            Everything.AsSpan(at, count).CopyTo(buffer);
            yield return buffer.AsMemory(0, count);
        }
    }

    [Fact]
    public async Task SlowFailingAndCancelledSources()
    {
        CancellationToken none = TestContext.Current.CancellationToken;
        WasmModule module = await WasmModule.CompileAsync(Source(int.MaxValue, null), cancellationToken: none);
        Assert.Equal(Everything, module.Data.Bytes);
        module = await WasmModule.CompileAsync(new MemoryStream(Everything), cancellationToken: none);
        Assert.Equal(Everything, module.Data.Bytes);

        await Assert.ThrowsAsync<IOException>(() => WasmModule.CompileAsync(Source(64, null), cancellationToken: none));

        using var stop = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => WasmModule.CompileAsync(Source(int.MaxValue, stop.Cancel), cancellationToken: stop.Token));

        var compiler = new WasmStreamingCompiler(cancellationToken: stop.Token);
        Assert.False(compiler.Append(Everything));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => compiler.FinishAsync());

        compiler = new WasmStreamingCompiler();
        compiler.Append(Everything.AsSpan(0, 40));
        compiler.Cancel();
        Assert.False(compiler.Append(Everything.AsSpan(40)));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => compiler.FinishAsync());

        compiler = new WasmStreamingCompiler();
        compiler.Append(Everything);
        _ = compiler.FinishAsync();
        Assert.Throws<InvalidOperationException>(() => compiler.Append([0]));
    }

    // Two bytes of a call that moves a thousand values are a thousand steps to check, so that a small module takes
    // many looks. With invalid, a later body fails and the whole module is compiled again at the end.
    private static byte[] SlowToCheck(bool invalid)
    {
        string values = string.Concat(Enumerable.Repeat(" i32", 1000));
        string calls = string.Concat(Enumerable.Repeat("call $make call $take ", 3000));
        string last = invalid ? "(func (result i32))" : "";
        return WasmText.ToBinary($"(module (func $make (result{values}) unreachable) (func $take (param{values})) (func {calls}) {last})");
    }

    // The threads that check bodies, and then the second pass over the whole module, each stop once nothing wants
    // the module.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnAbandonedCompileStopsInEitherPass(bool secondPass)
    {
        WasmStreamingCompiler? compiler = null;
        compiler = new WasmStreamingCompiler(
            null, WasmFeatures.All, abandoned: () => !secondPass || compiler!.CompiledWhole);
        compiler.Append(SlowToCheck(invalid: secondPass));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => compiler.FinishAsync());
        Assert.Equal(secondPass, compiler.CompiledWhole);
    }
}

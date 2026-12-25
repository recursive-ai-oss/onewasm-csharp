using System.Collections.Concurrent;
using RecursiveAI.OneWasm.Validation;

namespace RecursiveAI.OneWasm.Tests.Validation;

/// <summary>No module, and no owner of many, keeps every other background compile waiting.</summary>
public sealed class BackgroundCompileTests
{
    private static CancellationToken Test => TestContext.Current.CancellationToken;

    private static Task<WasmModule> Compile(CompileOwner owner, Func<bool>? abandoned = null) =>
        WasmStreamingCompiler.CompileOwnedAsync(
            [0, 97, 115, 109, 1, 0, 0, 0], WasmLimits.Default, WasmFeatures.All, Test, abandoned, owner);

    [Fact]
    public async Task StepsThatDoNotEndLeaveAThreadForAnotherOwner()
    {
        using var release = new ManualResetEventSlim();
        var stuck = new CompileOwner();
        Task<WasmModule>[] compiles = [.. Enumerable.Range(0, 2 * CompileScheduler.Limit).Select(_ => Compile(stuck, () =>
        {
            release.Wait(Test);
            return false;
        }))];
        try
        {
            await Compile(new CompileOwner()).WaitAsync(TimeSpan.FromSeconds(60), Test);
            Assert.InRange(CompileScheduler.Running(stuck), 0, CompileScheduler.Limit);
            Assert.All(compiles, compile => Assert.False(compile.IsCompleted));
        }
        finally
        {
            release.Set();
        }

        await Task.WhenAll(compiles);
    }

    // Enough code for several threads.
    private static byte[] Large()
    {
        byte[] body = [0, .. Enumerable.Repeat((byte[])[0x41, 0, 0x1A], 1000).SelectMany(i => i), 0x0B];
        return Wasm.Module(
            Wasm.Section(1, 1, 0x60, 0, 0),
            Wasm.Section(3, [.. Wasm.Leb(200), .. new byte[200]]),
            Wasm.Section(10, [.. Wasm.Leb(200), .. Enumerable.Repeat(body, 200).SelectMany(b => (byte[])[.. Wasm.Leb((uint)b.Length), .. b])]));
    }

    private static Task<WasmModule> Compile(CompileOwner owner, byte[] bytes, Func<bool>? abandoned = null) =>
        WasmStreamingCompiler.CompileOwnedAsync(bytes, WasmLimits.Default, WasmFeatures.All, Test, abandoned, owner);

    [Fact]
    public async Task AnOwnersCompilesFinishOneAfterAnother()
    {
        var owner = new CompileOwner();
        byte[] module = Large();
        using var queued = new ManualResetEventSlim();
        var compiles = new Task<WasmModule>[8 * CompileScheduler.Limit];
        bool? firstWasDone = null;
        for (int i = 0; i < compiles.Length; i++)
        {
            bool last = i == compiles.Length - 1;
            compiles[i] = Compile(owner, module, () =>
            {
                // Nothing moves until all are queued.
                queued.Wait(Test);
                if (last)
                {
                    firstWasDone ??= compiles[0].IsCompleted;
                }

                return false;
            });
        }

        queued.Set();
        await Task.WhenAll(compiles);
        Assert.True(firstWasDone);
    }

    [Fact]
    public async Task ASmallModuleDoesNotWaitForItsOwnersLargeOnes()
    {
        var owner = new CompileOwner();
        byte[] module = Large();
        using var queued = new ManualResetEventSlim();
        bool Held()
        {
            queued.Wait(Test);
            return false;
        }

        Task<WasmModule>[] large = [.. Enumerable.Range(0, 8 * CompileScheduler.Limit).Select(_ => Compile(owner, module, Held))];
        Task<WasmModule> small = Compile(owner);
        bool? lastWasDone = null;
        Task seen = small.ContinueWith(
            _ => lastWasDone = large[^1].IsCompleted, Test, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        queued.Set();
        await seen;
        Assert.False(lastWasDone);
        await Task.WhenAll(large);
    }

    [Fact]
    public async Task AStreamWaitingForBytesHoldsUpNoLaterCompile()
    {
        var owner = new CompileOwner();
        byte[] module = Large();
        var stream = new WasmStreamingCompiler(null, WasmFeatures.All, owner: owner, cancellationToken: Test);
        stream.Append(module.AsSpan(0, module.Length / 2));
        await Compile(owner, module).WaitAsync(TimeSpan.FromSeconds(60), Test);
        stream.Append(module.AsSpan(module.Length / 2));
        await stream.FinishAsync().WaitAsync(TimeSpan.FromSeconds(60), Test);
    }

    [Fact]
    public async Task ALargeCompileHasItsTurnThoughSmallOnesKeepComing()
    {
        var owner = new CompileOwner();
        Task<WasmModule>? large = null;
        int made = 0;
        using var queued = new ManualResetEventSlim();
        var last = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var smalls = new ConcurrentQueue<Task<WasmModule>>();

        // Each small compile asks for the next as it starts, until the large one is done or far too many were made.
        void Small()
        {
            bool first = true;
            smalls.Enqueue(Compile(owner, () =>
            {
                queued.Wait(Test);
                if (first)
                {
                    first = false;
                    if (!large!.IsCompleted && Interlocked.Increment(ref made) < 20_000)
                    {
                        Small();
                    }
                    else
                    {
                        last.TrySetResult();
                    }
                }

                return false;
            }));
        }

        large = Compile(owner, Large(), () =>
        {
            queued.Wait(Test);
            return false;
        });
        for (int i = 0; i < 4 * CompileScheduler.Limit; i++)
        {
            Small();
        }

        queued.Set();
        await last.Task.WaitAsync(TimeSpan.FromSeconds(60), Test);
        Assert.InRange(made, 1, 10_000);
        await large;

        // Each asks for the next before it ends, so none is left once all there are have ended.
        while (smalls.Any(compile => !compile.IsCompleted))
        {
            await Task.WhenAll(smalls);
        }
    }

    [Fact]
    public async Task CompilesGivenUpWhileTheyWaitLeaveTheQueue()
    {
        var owner = new CompileOwner();
        using var release = new ManualResetEventSlim();
        var wanted = new List<Task<WasmModule>>();

        // These hold all of the owner's threads, so that what follows only waits.
        for (int i = 0; i < CompileScheduler.Limit; i++)
        {
            wanted.Add(Compile(owner, () =>
            {
                release.Wait(Test);
                return false;
            }));
        }

        int waiting;
        try
        {
            for (int i = 0; i < 10_000; i++)
            {
                if (i % 100 == 0)
                {
                    wanted.Add(Compile(owner));
                }

                using var source = new CancellationTokenSource();
                Task<WasmModule> given = WasmStreamingCompiler.CompileOwnedAsync(
                    [0, 97, 115, 109, 1, 0, 0, 0], WasmLimits.Default, WasmFeatures.All, source.Token, owner: owner);
                source.Cancel();
                Assert.True(given.IsCanceled);
            }

            waiting = CompileScheduler.Waiting(owner);
        }
        finally
        {
            release.Set();
        }

        await Task.WhenAll(wanted).WaitAsync(TimeSpan.FromSeconds(60), Test);

        // A hundred of those waiting were still wanted.
        Assert.InRange(waiting, 100, 300);
    }

    // One function of one try_table, whose function type gives a thousand values: every clause hands them to the
    // function's label. A last clause may be added, whose bytes are given.
    private static byte[] TryTable(int clauses, params byte[] last)
    {
        byte[] values = [.. Wasm.Leb(1000), .. Enumerable.Repeat((byte)Wasm.I32, 1000)];
        byte[] shorter = [.. Wasm.Leb(999), .. Enumerable.Repeat((byte)Wasm.I32, 999)];
        int count = clauses + (last.Length > 0 ? 1 : 0);
        byte[] body =
        [
            0, 0x1F, 0x40, .. Wasm.Leb((uint)count), .. new byte[3 * clauses], .. last, 0x0B, 0x00, 0x0B,
        ];
        return Wasm.Module(
            Wasm.Section(1, [3, 0x60, .. values, 0, 0x60, 0, .. values, 0x60, .. shorter, 0]),
            Wasm.Section(3, 1, 1),
            Wasm.Section(13, 2, 0, 0, 0, 2),
            Wasm.Section(10, [1, .. Wasm.Leb((uint)body.Length), .. body]));
    }

    private static int Pauses(byte[] module)
    {
        var walker = new CodeWalker(WasmModule.Compile(module).Data);
        var sink = default(EmptySink);
        walker.EnterPausing(0, ref sink, static () => { }, Test);
        int pauses = 0;
        while (!walker.Run(ref sink))
        {
            pauses++;
        }

        return pauses;
    }

    [Fact]
    public void ARepeatedCatchClauseIsCheckedOnce() =>
        // Checking each would be two hundred million steps, and a pause every million.
        Assert.Equal(0, Pauses(TryTable(200_000)));

    [Fact]
    public void ALongTryTablePausesBetweenClauses() => Assert.InRange(Pauses(TryTable(1_500_000)), 1, 10);

    [Theory]
    [InlineData(new byte[] { 1, 0, 0 })] // catch_ref: the label takes no exception reference
    [InlineData(new byte[] { 0, 1, 0 })] // a tag with one value fewer
    [InlineData(new byte[] { 2, 0 })] // catch_all: no values
    public async Task AnInvalidClauseAfterRepeatedOnesIsStillRefused(byte[] clause)
    {
        byte[] module = TryTable(20, clause);
        var error = Assert.Throws<WasmCompileException>(() => WasmModule.Compile(module));
        Assert.Contains("type mismatch", error.Message);

        // After the clause come the two ends and the unreachable between them.
        Assert.Equal(module.Length - 3, error.Offset);
        var background = await Assert.ThrowsAsync<WasmCompileException>(() => WasmModule.CompileAsync(module, null, Test));
        Assert.Equal(error.Message, background.Message);
    }
}

using System.Collections.Concurrent;
using RecursiveAI.OneWasm.Validation;

namespace RecursiveAI.OneWasm.Tests.Validation;

/// <summary>
/// No module, and no owner of many, keeps every other background compile waiting. What must not come first is held
/// at a gate until what must has happened, so that a wrong order stops the test and the speed of the machine does not
/// matter. Nothing a compile waits at is disposed: it may still be on its way there when a test fails.
/// </summary>
public sealed class BackgroundCompileTests
{
    private static CancellationToken Test => TestContext.Current.CancellationToken;

    private static Task<WasmModule> Compile(CompileOwner owner, Func<bool>? abandoned = null) =>
        WasmStreamingCompiler.CompileOwnedAsync(
            [0, 97, 115, 109, 1, 0, 0, 0], WasmLimits.Default, WasmFeatures.All, Test, abandoned, owner);

    [Fact]
    public async Task StepsThatDoNotEndLeaveAThreadForAnotherOwner()
    {
        var release = new ManualResetEventSlim();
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

    private sealed class Gate
    {
        private volatile bool _open;
        private volatile bool _stuck;

        /// <summary>Whether something held here was never let go by what it waited for.</summary>
        public bool Stuck => _stuck;

        public void Open() => _open = true;

        /// <summary>Holds a compile until all are queued.</summary>
        public bool Queued()
        {
            Until(() => _open);
            return false;
        }

        /// <summary>Holds the caller until the condition is true; a minute means that it never will be.</summary>
        public void Until(Func<bool> condition)
        {
            if (!_stuck && !SpinWait.SpinUntil(condition, TimeSpan.FromSeconds(60)))
            {
                _stuck = true;
            }
        }

        /// <summary>Lets a compile have its first turn, and holds it at its next until the condition is true.</summary>
        public Func<bool> AfterOneTurn(Func<bool> condition)
        {
            int calls = 0;
            return () =>
            {
                Queued();
                if (Interlocked.Increment(ref calls) > 1)
                {
                    Until(condition);
                }

                return false;
            };
        }
    }

    [Fact]
    public async Task AnOwnersCompilesFinishOneAfterAnother()
    {
        var owner = new CompileOwner();
        byte[] module = Large();
        var gate = new Gate();
        var compiles = new Task<WasmModule>[8 * CompileScheduler.Limit];
        compiles[0] = Compile(owner, module, gate.Queued);

        // The later ones go no further until the first is done, which it must get to with them waiting.
        for (int i = 1; i < compiles.Length; i++)
        {
            compiles[i] = Compile(owner, module, gate.AfterOneTurn(() => compiles[0].IsCompleted));
        }

        gate.Open();
        await Task.WhenAll(compiles);
        Assert.False(gate.Stuck);
    }

    [Fact]
    public async Task ASmallModuleDoesNotWaitForItsOwnersLargeOnes()
    {
        var owner = new CompileOwner();
        byte[] module = Large();
        var gate = new Gate();
        Task<WasmModule>? small = null;
        Task<WasmModule>[] large = [.. Enumerable.Range(0, 8 * CompileScheduler.Limit)
            .Select(_ => Compile(owner, module, gate.AfterOneTurn(() => small!.IsCompleted)))];
        small = Compile(owner);
        gate.Open();
        await small;
        await Task.WhenAll(large);
        Assert.False(gate.Stuck);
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
        var gate = new Gate();
        Task<WasmModule> large = Compile(owner, Large(), gate.Queued);
        var smalls = new ConcurrentQueue<Task<WasmModule>>();
        int made = 0;

        // Each small compile asks for the next as it starts, until the large one is done. Far past its head start
        // they wait for the large one, which must therefore get its turns.
        void Small()
        {
            int number = Interlocked.Increment(ref made);
            bool first = true;
            smalls.Enqueue(Compile(owner, () =>
            {
                gate.Queued();
                if (first)
                {
                    first = false;
                    if (number > 4 * WasmStreamingCompiler.HeadStart)
                    {
                        gate.Until(() => large.IsCompleted);
                    }

                    if (!large.IsCompleted && !gate.Stuck)
                    {
                        Small();
                    }
                }

                return false;
            }));
        }

        for (int i = 0; i < 4 * CompileScheduler.Limit; i++)
        {
            Small();
        }

        gate.Open();
        await large;

        // Each asks for the next before it ends, so none is left once all have ended and no more were added.
        int count;
        do
        {
            count = smalls.Count;
            await Task.WhenAll(smalls);
        }
        while (smalls.Count != count);

        Assert.False(gate.Stuck);
    }

    [Fact]
    public async Task CompilesGivenUpWhileTheyWaitLeaveTheQueue()
    {
        var owner = new CompileOwner();
        var release = new ManualResetEventSlim();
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

using System.Diagnostics;
using System.Globalization;
using System.Text;
using RecursiveAI.OneWasm.Text;

namespace RecursiveAI.OneWasm.Tests.Runtime;

public class HostileCostTests
{
    private const string Divide = "local.get 0 local.get 0 i64.div_u local.set 0 ";

    private static WasmInstance Straight(string body, WasmStore store) =>
        Wat.Load($"(module (func (export \"f\") (local i64) i64.const 1 local.set 0 {body}))", store: store);

    private static string Times(string text, int n) => new StringBuilder(text.Length * n).Insert(0, text, n).ToString();

    // Work, not time, says how far code runs between two looks at the clock: a unit for every hundred or so
    // instructions, in a straight line, around forward branches and across blocks.
    [Theory]
    [InlineData("{0}", 4)]
    [InlineData("(block {0} br 0)", 4)]
    [InlineData("(block {0} (br_if 0 (i32.const 0)))", 4)]
    [InlineData("(if (i32.const 1) (then {0}) (else {0}))", 4)]
    public void LongCodeIsChargedByItsLength(string shape, int perInstruction)
    {
        // 100 blocks of 40 instructions, 10 of them divisions.
        string body = Times(string.Format(CultureInfo.InvariantCulture, shape, Times(Divide, 10)), 100);
        foreach (WasmExecutionMode mode in new[] { WasmExecutionMode.InterpreterOnly, WasmExecutionMode.Eager })
        {
            var store = new WasmStore { ExecutionMode = mode };
            WasmInstance instance = Straight(body, store);
            long before = store.RemainingWork;
            instance.GetFunction("f").Invoke();
            long spent = before - store.RemainingWork;
            Assert.InRange(spent, 100 * 10 * (3 + perInstruction) / 200, 100);
        }
    }

    // A turn that skips forward over most of its text runs little of it, and a switch pays for its case alone.
    [Fact]
    public void ALargeSwitchCostsATurnAUnit()
    {
        string labels = string.Join(' ', Enumerable.Range(0, 200));
        var store = new WasmStore();
        WasmInstance instance = Wat.Load(
            $"(module (func (export \"f\") (local i32) (block $out (loop $l {Times("block ", 200)} (br_if $out (i32.ge_u (local.tee 0 (i32.add (local.get 0) (i32.const 1))) (i32.const 1000))) (br_table {labels} (i32.rem_u (local.get 0) (i32.const 200))) {Times("end nop nop br $l ", 200)}))))",
            store: store);
        long before = store.RemainingWork;
        instance.GetFunction("f").Invoke();
        Assert.InRange(before - store.RemainingWork, 1000, 1010);
    }

    // A turn of a million divisions takes some milliseconds, so a clock read every thousand turns would be seconds
    // late. The bound allows a busy machine several times what the first call needs to translate the function.
    [Theory]
    [InlineData(WasmExecutionMode.InterpreterOnly)]
    [InlineData(WasmExecutionMode.Eager)]
    public void TheTimeLimitDoesNotWaitForLongLoopTurns(WasmExecutionMode mode)
    {
        var store = new WasmStore(new WasmLimits { MaxExecutionTime = TimeSpan.FromMilliseconds(200) }) { ExecutionMode = mode };
        WasmInstance instance = Straight($"(loop {Times(Divide, 1_000_000)} br 0)", store);

        // Ends a loop that the limit failed to stop, as another kind.
        using var backstop = new Timer(_ => store.Terminate(), null, TimeSpan.FromSeconds(60), Timeout.InfiniteTimeSpan);

        for (int i = 0; i < 2; i++)
        {
            long start = Stopwatch.GetTimestamp();
            Assert.Equal(WasmLimitKind.Time, Assert.Throws<WasmLimitException>(() => instance.GetFunction("f").Invoke()).Kind);
            Assert.InRange(Stopwatch.GetElapsedTime(start), TimeSpan.FromMilliseconds(190), TimeSpan.FromSeconds(50));
        }
    }

    // Translating at the first call is not counted as work, and still stops.
    [Fact]
    public void TranslationStopsForTerminateAndTheTimeLimit()
    {
        WasmModule module = WasmModule.Compile(WasmText.ToBinary($"(module (func (export \"f\") {Times("nop ", 2_000_000)}))"));
        var limited = new WasmStore(new WasmLimits { MaxExecutionTime = TimeSpan.FromTicks(1) });
        WasmFunction late = limited.Instantiate(module).GetFunction("f");
        Assert.Equal(WasmLimitKind.Time, Assert.Throws<WasmLimitException>(() => late.Invoke()).Kind);
        Assert.Null(late.Code);

        var store = new WasmStore();
        store.Instantiate(module).GetFunction("f").Invoke();
    }

    // Two bytes of a call can move a thousand values, which counts for the call as well.
    [Fact]
    public void CallsThatMoveManyValuesCostMore()
    {
        string values = Times(" i64", 800);
        var store = new WasmStore();
        WasmInstance instance = Wat.Load(
            $"(module (func $take (param{values})) (func (export \"f\") {Times("i64.const 0 ", 800)} call $take))", store: store);
        long before = store.RemainingWork;
        instance.GetFunction("f").Invoke();
        Assert.InRange(before - store.RemainingWork, 100, 120);
    }

    // A tail call of two bytes compares all of the callee's results, so they count as steps too.
    [Fact]
    public void ValidationPollsDuringTailCallsWithManyResults()
    {
        byte[] module = WasmText.ToBinary(
            $"(module (func $f (result{Times(" i32", 1000)}) unreachable {Times("return_call $f ", 5000)}))");
        int polls = 0;
        WasmModule.CompileOwned([.. module], WasmLimits.Default, WasmFeatures.All, () => polls++, onThisThread: true, cancellationToken: TestContext.Current.CancellationToken);
        Assert.InRange(polls, 4, 6);
    }

    // Each expression is too short to reach a poll by itself, so they are counted together.
    [Theory]
    [InlineData("global", "(global i32 i32.const 1 i32.const 2 i32.add)")]
    [InlineData("element", "(elem funcref (ref.null func))")]
    [InlineData("data", "(data (i32.const 0) \"\")")]
    public void ValidationPollsAcrossConstantExpressions(string kind, string field)
    {
        string memory = kind == "data" ? "(memory 1)" : "";
        byte[] module = WasmText.ToBinary($"(module {memory}{Times(field, 90_000)})");
        int polls = 0;
        WasmModule.CompileOwned([.. module], WasmLimits.Default, WasmFeatures.All, () => polls++, onThisThread: true, cancellationToken: TestContext.Current.CancellationToken);
        Assert.InRange(polls, 2, 5);
    }

    // A module can have tens of millions of sections and a million types, none of which has a body to check.
    [Theory]
    [InlineData("custom sections")]
    [InlineData("types")]
    [InlineData("one group of types")]
    public void LoadingPollsAcrossASectionsItems(string items)
    {
        const int Count = 200_000;
        byte[] leb = [0xC0, 0x9A, 0x0C]; // 200,000
        byte[] functions = [.. Enumerable.Repeat(new byte[] { 0x60, 0, 0 }, Count).SelectMany(t => t)];
        byte[] body = items switch
        {
            "custom sections" => [.. Enumerable.Repeat(new byte[] { 0, 1, 0 }, Count).SelectMany(s => s)],
            "types" => Section(1, [.. leb, .. functions]),
            _ => Section(1, [1, 0x4E, .. leb, .. functions]),
        };
        byte[] module = [0, (byte)'a', (byte)'s', (byte)'m', 1, 0, 0, 0, .. body];
        int polls = 0;
        WasmModule.CompileOwned([.. module], WasmLimits.Default, WasmFeatures.All, () => polls++, onThisThread: true,
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.InRange(polls, 5, 20);
        Assert.Throws<TimeoutException>(() => WasmModule.CompileOwned(
            [.. module], WasmLimits.Default, WasmFeatures.All, () => throw new TimeoutException(), onThisThread: true,
            cancellationToken: TestContext.Current.CancellationToken));

        static byte[] Section(byte id, byte[] content)
        {
            var length = new List<byte>();
            for (uint left = (uint)content.Length; ; left >>= 7)
            {
                length.Add((byte)(left < 0x80 ? left : left | 0x80));
                if (left < 0x80)
                {
                    return [id, .. length, .. content];
                }
            }
        }
    }

    // Sections are read as they arrive too, where a module given up, or the host's token, has to be seen.
    [Theory]
    [InlineData("elements")]
    [InlineData("custom sections")]
    public async Task ReadingSectionsOfAStreamedModuleCanBeStopped(string items)
    {
        byte[] module = items == "elements"
            ? WasmText.ToBinary($"(module (func $f) (elem func{Times(" $f", 3_000_000)}))")
            : [0, (byte)'a', (byte)'s', (byte)'m', 1, 0, 0, 0, .. Enumerable.Repeat(new byte[] { 0, 1, 0 }, 200_000).SelectMany(s => s)];

        // Abandoned: the compile ends while it reads, without being asked for its result.
        var abandoned = new WasmStreamingCompiler(null, WasmFeatures.All, abandoned: () => true);
        abandoned.Append(module);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => abandoned.Completion.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));

        // The token, cancelled at the first look, ends the read at the next.
        using var source = new CancellationTokenSource();
        Assert.Throws<OperationCanceledException>(() => WasmModule.CompileOwned(
            [.. module], WasmLimits.Default, WasmFeatures.All,
            () =>
            {
                Assert.False(source.IsCancellationRequested);
                source.Cancel();
            },
            onThisThread: true, cancellationToken: source.Token));
    }

    // Declarations of no locals are read before any instruction.
    [Fact]
    public void LoadingPollsAcrossGroupsOfLocals()
    {
        // Two bodies of 1,500,000 groups, each of no i32.
        byte[] body = [0xE0, 0xC6, 0x5B, .. Enumerable.Repeat(new byte[] { 0, 0x7F }, 1_500_000).SelectMany(g => g), 0x0B];
        byte[] code = [2, .. Sized(body), .. Sized(body)];
        byte[] module =
        [
            0, (byte)'a', (byte)'s', (byte)'m', 1, 0, 0, 0, 1, 4, 1, 0x60, 0, 0, 3, 3, 2, 0, 0, 10, .. Sized(code),
        ];
        int polls = 0;
        WasmModule.CompileOwned(
            [.. module], WasmLimits.Default, WasmFeatures.All, () => polls++, onThisThread: true,
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.InRange(polls, 2, 3);

        static byte[] Sized(byte[] content)
        {
            var bytes = new List<byte>();
            uint left = (uint)content.Length;
            for (; left >= 0x80; left >>= 7)
            {
                bytes.Add((byte)(left | 0x80));
            }

            return [.. bytes, (byte)left, .. content];
        }
    }

    // Instantiating makes an object for each of these before any code runs.
    [Theory]
    [InlineData("(tag)")]
    [InlineData("(func)")]
    [InlineData("(export \"#\" (func 0))")]
    public void MakingAnInstancesObjectsCanBeStopped(string field)
    {
        string fields = string.Concat(Enumerable.Range(0, 100_000).Select(i => field.Replace("#", $"{i}")));
        WasmModule module = WasmModule.Compile(WasmText.ToBinary($"(module (func) {fields})"));

        // No work reaches a checkpoint.
        var store = new WasmStore { CheckpointInterval = int.MaxValue };
        store.Checkpoint = () => throw new TimeoutException();
        Assert.Throws<TimeoutException>(() => store.Instantiate(module));
        store.Checkpoint = null;
        store.Instantiate(module);
    }

    [Fact]
    public void TooManyCustomSectionsAreRefused()
    {
        byte[] module =
        [
            0, (byte)'a', (byte)'s', (byte)'m', 1, 0, 0, 0,
            .. Enumerable.Repeat(new byte[] { 0, 1, 0 }, 1_000_001).SelectMany(s => s),
        ];
        WasmLimitException error = Assert.Throws<WasmLimitException>(() => WasmModule.Compile(module));
        Assert.Equal(WasmLimitKind.Definitions, error.Kind);
        Assert.Equal(1_000_000, WasmModule.Compile(module.AsSpan(0, module.Length - 3)).CustomSections.Count);
    }

    // Instantiating reads a segment's entries again before any of them is work.
    [Theory]
    [InlineData("(elem func", " $f", 1_500_000)]
    [InlineData("(elem funcref", " (ref.func $f)", 200_000)]
    public void ReadingASegmentAgainCanBeStopped(string open, string entry, int entries)
    {
        WasmModule module = WasmModule.Compile(WasmText.ToBinary($"(module (func $f) {open}{Times(entry, entries)}))"));

        // No work reaches a checkpoint, so only reading calls it.
        var store = new WasmStore { CheckpointInterval = int.MaxValue };
        store.Checkpoint = () => throw new TimeoutException();
        Assert.Throws<TimeoutException>(() => store.Instantiate(module));
        store.Checkpoint = null;
        store.Instantiate(module);
    }

    // The calls of the poll are counted in steps, values included, so they are the same every time.
    [Fact]
    public void ValidationPollsAlikeEveryTimeAndCanBeStopped()
    {
        string values = Times(" i32", 1000);
        byte[] module = WasmText.ToBinary(
            $"(module (func $make (result{values}) unreachable) (func $take (param{values})) (func {Times("call $make call $take ", 3000)}))");
        int first = 0;
        int second = 0;
        WasmModule.CompileOwned([.. module], WasmLimits.Default, WasmFeatures.All, () => first++, onThisThread: true, TestContext.Current.CancellationToken);
        WasmModule.CompileOwned([.. module], WasmLimits.Default, WasmFeatures.All, () => second++, onThisThread: true, TestContext.Current.CancellationToken);
        Assert.InRange(first, 4, 8);
        Assert.Equal(first, second);
        Assert.Throws<OperationCanceledException>(() => WasmModule.CompileOwned(
            [.. module], WasmLimits.Default, WasmFeatures.All, () => throw new OperationCanceledException(), cancellationToken: TestContext.Current.CancellationToken));
    }

    // Two bytes of a throw can move a thousand values, and a module can throw and catch for ever.
    [Theory]
    [InlineData(WasmExecutionMode.InterpreterOnly)]
    [InlineData(WasmExecutionMode.Eager)]
    public void ThrowingManyValuesCostsMore(WasmExecutionMode mode)
    {
        string values = Times(" i64", 800);
        var store = new WasmStore { ExecutionMode = mode };
        WasmInstance instance = Wat.Load(
            $"(module (type $b (func (result{values}))) (tag $t (param{values})) (func (export \"f\") block (type $b) try_table (catch $t 0) {Times("i64.const 0 ", 800)} throw $t end unreachable end {Times("drop ", 800)}))",
            store: store);
        long before = store.RemainingWork;
        instance.GetFunction("f").Invoke();

        // 400 for the values the throw moves and 100 for those the handler takes, and a little for the code.
        Assert.InRange(before - store.RemainingWork, 500, 550);
    }

    // Each element expression is a unit, so that millions of them can be stopped.
    [Fact]
    public void ElementExpressionsAreCounted()
    {
        var store = new WasmStore(new WasmLimits { MaxWork = 1000 });
        WasmModule module = WasmModule.Compile(WasmText.ToBinary($"(module (elem funcref {Times("(ref.null func) ", 2000)}))"));
        Assert.Equal(WasmLimitKind.Work, Assert.Throws<WasmLimitException>(() => store.Instantiate(module)).Kind);
    }

    // br_if over a long label skips the values it has just checked, but not what has changed since.
    [Fact]
    public void BranchesOverLongLabelsAreStillChecked()
    {
        string types = Times(" i32", 20);
        string values = Times("i32.const 7 ", 20);
        const string Again = "(br_if 0 (i32.const 0)) ";
        string Module(string between) =>
            $"(module (func (result{types}) {values} {Again} {between} {Again}))";

        WasmModule.Compile(WasmText.ToBinary(Module("")));
        WasmModule.Compile(WasmText.ToBinary(Module("drop i32.const 1")));
        Assert.Throws<WasmCompileException>(() => WasmModule.Compile(WasmText.ToBinary(Module("drop i64.const 1"))));
        Assert.Throws<WasmCompileException>(() => WasmModule.Compile(WasmText.ToBinary(Module("(block (br_if 1 (i32.const 0)))"))));
    }

    // Work of every size: calls, loop turns, a br_table, growth and long fills, several checkpoints apart and
    // within one.
    private const string Mixed = """
        (module
          (memory 1)
          (func $leaf (param i32) (result i32) local.get 0 i32.const 1 i32.add)
          (func $turns (param i32) (local i32)
            (loop $l (local.set 1 (call $leaf (local.get 1))) (br_if $l (i32.lt_u (local.get 1) (local.get 0)))))
          (func $table (param i32)
            (loop $l
              (block $out
                (local.set 0 (i32.sub (local.get 0) (i32.const 1)))
                (br_table $out $l (i32.ne (local.get 0) (i32.const 0))))))
          (func (export "f")
            (local i32)
            (loop $again
              (call $turns (i32.const 777))
              (drop (memory.grow (i32.const 200)))
              (call $table (i32.const 1234))
              (memory.fill (i32.const 0) (i32.const 0) (i32.const 3000000))
              (call $turns (i32.const 20000))
              (br_if $again (i32.lt_u (local.tee 0 (i32.add (local.get 0) (i32.const 1))) (i32.const 6))))))
        """;

    [Theory]
    [InlineData(1)]
    [InlineData(1000)]
    [InlineData(9973)]
    [InlineData(500_000)]
    public void EveryModeMakesTheSameCheckpoints(int interval)
    {
        List<long> expected = Checkpoints(WasmExecutionMode.InterpreterOnly, interval);
        Assert.NotEmpty(expected);
        Assert.Equal(expected, Checkpoints(WasmExecutionMode.Eager, interval));
        Assert.Equal(expected, Checkpoints(WasmExecutionMode.Auto, interval));
    }

    // The work left at each checkpoint and at the end.
    private static List<long> Checkpoints(WasmExecutionMode mode, int interval)
    {
        const long Budget = 1L << 40;
        var store = new WasmStore { ExecutionMode = mode, CheckpointInterval = interval };
        WasmInstance instance = Wat.Load(Mixed, store: store);
        var seen = new List<long>();
        store.RemainingWork = Budget;
        store.Checkpoint = () => seen.Add(Budget - store.RemainingWork);
        for (int i = 0; i < 3; i++)
        {
            instance.GetFunction("f").Invoke();
        }

        seen.Add(Budget - store.RemainingWork);
        return seen;
    }

    // Vectors, throws through handlers that rethrow and take many values, and an exception that passes compiled
    // frames of a module without tags: the same checkpoints, and the same end of any budget, in every mode.
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(7)]
    [InlineData(100)]
    public void VectorsAndExceptionsMakeTheSameCheckpointsInEveryMode(int interval)
    {
        foreach (long budget in (ReadOnlySpan<long>)[1L << 40, 3, 5, 9, 17, 30, 31, 32, 33, 34, 60, 100, 250, 400])
        {
            List<long> expected = Raising(WasmExecutionMode.InterpreterOnly, interval, budget);
            Assert.Equal(expected, Raising(WasmExecutionMode.Eager, interval, budget));
            Assert.Equal(expected, Raising(WasmExecutionMode.Auto, interval, budget));
        }
    }

    private static List<long> Raising(WasmExecutionMode mode, int interval, long budget)
    {
        const string thrower = """
            (module (tag $e (export "e")) (func (export "t") (throw $e)))
            """;
        const string plain = """
            (module
              (import "a" "t" (func $t))
              (func $p (param i32) (if (local.get 0) (then (call $p (i32.sub (local.get 0) (i32.const 1)))) (else (call $t))))
              (func (export "p") (call $p (i32.const 2))))
            """;
        string roots = string.Concat(Enumerable.Repeat("f64x2.sqrt ", 200));
        string many = string.Concat(Enumerable.Repeat(" i64", 200));
        string values = string.Concat(Enumerable.Repeat("(i64.const 1) ", 200));
        string drops = string.Concat(Enumerable.Repeat("drop ", 200));
        string tagged = $"""
            (module
              (import "a" "e" (tag $e))
              (import "l" "p" (func $p))
              (tag $m (param{many}))
              (func $throw (throw $m {values}))
              (func (export "f") (local $v v128) (local $i i32)
                (loop $next
                  (block $h (try_table (catch $e $h) (call $p)))
                  (block $h (result{many}) (try_table (catch $m $h) (call $throw)) unreachable) {drops}
                  (try (do (try (do (call $p)) (catch_all rethrow 0))) (catch_all))
                  local.get $v {roots} local.set $v
                  (br_if $next (i32.lt_u (local.tee $i (i32.add (local.get $i) (i32.const 1))) (i32.const 3))))))
            """;
        var store = new WasmStore { ExecutionMode = mode, CheckpointInterval = interval, CompileInBackground = false };
        WasmInstance a = Wat.Load(thrower, store: store);
        WasmInstance l = Wat.Load(plain, new WasmImports().Add("a", "t", a.GetFunction("t")), store);
        WasmInstance instance = Wat.Load(
            tagged, new WasmImports().Add("a", "e", a.GetTag("e")).Add("l", "p", l.GetFunction("p")), store);
        var seen = new List<long>();
        store.Checkpoint = () => seen.Add(budget - store.RemainingWork);
        for (int i = 0; i < 3; i++)
        {
            store.RemainingWork = budget;
            try
            {
                instance.GetFunction("f").Invoke();
                seen.Add(-1);
            }
            catch (WasmLimitException)
            {
                seen.Add(-2);
            }

            seen.Add(budget - store.RemainingWork);
        }

        return seen;
    }

    // 200,000 labels of 1,000 values each: 200 million comparisons, if each label is looked at again.
    [Fact]
    public void ABranchTableOverLongLabelsIsQuickToCheck()
    {
        const int Values = 1000;
        string results = string.Concat(Enumerable.Repeat(" i32", Values));
        string constants = string.Concat(Enumerable.Repeat("i32.const 7 ", Values));
        string labels = string.Concat(Enumerable.Repeat("0 ", 200_000));
        byte[] module = WasmText.ToBinary($"(module (func (export \"f\") (result{results}) {constants} i32.const 0 br_table {labels}))");
        // The validator asks to be stopped once for about every million steps. Counting that, and not time, is the
        // same on every machine: looking at each label again would be some two hundred times.
        int asked = 0;
        WasmModule compiled = WasmModule.CompileOwned(
            module, WasmLimits.Default, WasmFeatures.All, () => asked++, onThisThread: true,
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.InRange(asked, 0, 10);

        // The translation at the first call walks the same labels.
        var store = new WasmStore { ExecutionMode = WasmExecutionMode.InterpreterOnly };
        WasmValue[] returned = store.Instantiate(compiled).GetFunction("f").Invoke();
        Assert.All(returned, value => Assert.Equal(7, value.AsInt32()));
    }
}

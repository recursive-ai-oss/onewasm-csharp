using System.Globalization;
using System.Runtime.CompilerServices;
using RecursiveAI.OneWasm.Runtime.Compiled;
using RecursiveAI.OneWasm.Tests.Runtime;
using RecursiveAI.OneWasm.Text;

namespace RecursiveAI.OneWasm.Tests.Compiled;

public class TierTests
{
    private const string Loops = """
        (module
          (func (export "sum") (param $n i32) (result i64) (local $i i32) (local $s i64)
            i64.const 1000
            (loop $outer (param i64) (result i64)
              (local.set $i (i32.const 0))
              (loop $inner
                (local.set $s (i64.add (local.get $s) (i64.extend_i32_u (local.get $i))))
                (br_if $inner (i32.lt_u (local.tee $i (i32.add (local.get $i) (i32.const 1))) (i32.const 100))))
              i64.const 1 i64.add
              (br_if $outer (i32.gt_s (local.tee $n (i32.sub (local.get $n) (i32.const 1))) (i32.const 0))))
            local.get $s i64.add)
          (func $down (export "down") (param i32) (result i32)
            local.get 0
            (if (result i32)
              (then local.get 0 i32.const 1 i32.sub call $down i32.const 1 i32.add)
              (else i32.const 0))))
        """;

    // A branch on the result of a rotation by a constant, or of the shifts that spell one. The argument is 0 or -1
    // by way of a block, so that the .NET compiler knows nothing else about it; optimized builds are what matters.
    [Theory]
    [InlineData("i32", "i32.const 1 i32.rotl")]
    [InlineData("i32", "i32.const 3 i32.rotr")]
    [InlineData("i64", "i64.const 1 i64.rotl")]
    [InlineData("i64", "i64.const 3 i64.rotr")]
    [InlineData("i32", "i32.const 5 i32.shl local.get 0 i32.const 27 i32.shr_u i32.or")]
    [InlineData("i32", "i32.const 31 i32.shl local.get 0 i32.const 1 i32.shr_u i32.xor")]
    [InlineData("i64", "i64.const 5 i64.shl local.get 0 i64.const 59 i64.shr_u i64.or")]
    [InlineData("i64", "i64.const 63 i64.shl local.get 0 i64.const 1 i64.shr_u i64.xor")]
    public void BranchesAfterRotationsGoTheRightWay(string type, string operation)
    {
        string test = type == "i64" ? "i64.const 0 i64.ne" : "";
        string text = $"(module (func (export \"f\") (param {type}) (result i32) local.get 0 {operation} {test} "
            + "if (result i32) i32.const 1 else i32.const 0 end))";
        WasmInstance expected = Wat.Load(text, store: Store(WasmExecutionMode.InterpreterOnly));
        WasmInstance actual = Wat.Load(text, store: Store(WasmExecutionMode.Eager));
        foreach (long value in (ReadOnlySpan<long>)[0, -1, 1, 5, int.MinValue, long.MinValue])
        {
            WasmValue argument = type == "i64" ? (WasmValue)value : (WasmValue)(int)value;
            Assert.Equal(expected.Call("f", argument), actual.Call("f", argument));
        }

        Assert.NotNull(actual.GetFunction("f").Compiled);
    }

    // A reinterpreted narrow load must not read the bytes beyond it, least of all past the end of the memory.
    [Theory]
    [InlineData("i32.load8_u", "f32")]
    [InlineData("i32.load16_u", "f32")]
    [InlineData("i32.load16_s", "f32")]
    [InlineData("i64.load8_u", "f64")]
    [InlineData("i64.load16_u", "f64")]
    public void ReinterpretedLoadsReadOnlyTheirOwnBytes(string load, string type)
    {
        string integer = type == "f32" ? "i32" : "i64";
        string text = $"(module (memory 1) (data (i32.const 0) \"\\01\\02\\03\\04\\05\\06\\07\\08\") "
            + $"(data (i32.const 65528) \"\\01\\02\\03\\04\\05\\06\\07\\08\") "
            + $"(func (export \"f\") (param i32) (result {integer}) local.get 0 {load} {type}.reinterpret_{integer} {integer}.reinterpret_{type}))";
        WasmInstance expected = Wat.Load(text, store: Store(WasmExecutionMode.InterpreterOnly));
        WasmInstance actual = Wat.Load(text, store: Store(WasmExecutionMode.Eager));
        foreach (int address in (ReadOnlySpan<int>)[0, 65534])
        {
            Assert.Equal(expected.Call("f", address), actual.Call("f", address));
        }

        Assert.NotNull(actual.GetFunction("f").Compiled);
    }

    [Theory]
    [InlineData("(local anyref)")]
    [InlineData("i32.const 0 ref.i31 drop")]
    public void WhatCannotBeCompiledYetStaysInterpreted(string body)
    {
        WasmStore store = Store(WasmExecutionMode.Eager);
        WasmInstance instance = Wat.Load($"(module (func (export \"f\") {body}))", store: store);
        WasmValue[] arguments = [.. instance.GetFunction("f").FunctionType.Parameters.Select(WasmValue.Default)];
        instance.Call("f", arguments);
        Assert.Null(instance.GetFunction("f").Compiled);
    }

    // Compiled code leaves an operand where it is until something needs it in its own local. What has been read
    // from a local, or computed, must be the value of that moment whatever is written afterwards.
    [Theory]
    [InlineData("local.get 0 (local.set 0 (i32.const 7)) local.get 0 i32.sub")]
    [InlineData("local.get 0 local.get 0 (local.set 0 (i32.const 9)) i32.add local.get 0 i32.add")]
    [InlineData("(local.tee 0 (i32.const 5)) (local.set 0 (i32.const 6)) local.get 0 i32.sub")]
    [InlineData("local.get 0 (i32.add (local.get 0) (i32.const 1)) local.set 0 local.get 0 i32.sub")]
    [InlineData("(i32.mul (local.get 0) (i32.const 3)) (block (br_if 0 (local.get 0)) (local.set 0 (i32.const 2))) local.get 0 i32.add")]
    [InlineData("(i32.mul (local.get 0) (i32.const 3)) local.get 0 (i32.add (local.get 0) (i32.const 4)) (if (param i32 i32) (result i32) (then i32.sub) (else i32.add))")]
    [InlineData("(block (result i32) (i32.add (local.get 0) (i32.const 2)) (br_if 0 (local.get 0)) drop (i32.const 1))")]
    [InlineData("local.get 0 (local.set 1 (v128.const i64x2 1 2)) local.get 1 (local.set 1 (v128.const i64x2 3 4)) i64x2.extract_lane 1 i32.wrap_i64 i32.add")]
    [InlineData("local.get 1 drop (i32.add (local.get 0) (local.get 0))")]
    [InlineData("local.get 0 (try (do (local.set 0 (i32.const 11)) (throw $e)) (catch $e)) local.get 0 i32.sub")]
    [InlineData("local.get 0 (block $h (try_table (catch_all $h) (local.set 0 (i32.const 13)) (throw $e))) local.get 0 i32.sub")]
    public void OperandsKeepTheValueTheyWereReadWith(string body)
    {
        string text = $"(module (tag $e) (func (export \"f\") (param i32) (result i32) (local v128) {body}))";
        WasmInstance expected = Wat.Load(text, store: Store(WasmExecutionMode.InterpreterOnly));
        WasmInstance actual = Wat.Load(text, store: Store(WasmExecutionMode.Eager));
        foreach (int value in (ReadOnlySpan<int>)[0, 1, -1, 1000])
        {
            Assert.Equal(expected.Call("f", value), actual.Call("f", value));
        }

        Assert.NotNull(actual.GetFunction("f").Compiled);
    }

    private static WasmStore Store(WasmExecutionMode compilation, WasmLimits? limits = null) =>
        new(limits) { ExecutionMode = compilation, CompileInBackground = false };

    // Only loop headers compile, from the first turn.
    private static WasmStore AtLoops() => new()
    {
        ExecutionMode = WasmExecutionMode.Auto,
        CompileInBackground = false,
        CallThreshold = int.MaxValue,
        CompileLoopsAtOnce = true,
    };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CompiledCodeGivesTheSameResultsAndWork(bool atLoops)
    {
        WasmStore interpreter = Store(WasmExecutionMode.InterpreterOnly);
        WasmStore compiled = atLoops ? AtLoops() : Store(WasmExecutionMode.Eager);
        WasmInstance expected = Wat.Load(Loops, store: interpreter);
        WasmInstance actual = Wat.Load(Loops, store: compiled);

        Assert.Equal(expected.Call("sum", 50), actual.Call("sum", 50));
        Assert.Equal(expected.Call("down", 100), actual.Call("down", 100));
        Assert.Equal(interpreter.RemainingWork, compiled.RemainingWork);

        var code = actual.GetFunction("sum").Code!.Tiering;
        Assert.NotNull(atLoops ? code.Loops![1]?.Body ?? code.Loops[0]?.Body : code.Entry.Body);
    }

    // Long enough that the store's work comes due many times inside the loop, where compiled code puts every value
    // in the frame around the call: locals of each type, operands below the loop and the loop's parameter. With
    // many locals it calls without doing so.
    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(false, 40)]
    [InlineData(true, 40)]
    public void LoopValuesSurviveTheWorkThatComesDueInTheLoop(bool atLoops, int more)
    {
        string text = $$"""
            (module
              (memory 1)
              (elem declare func $f)
              (func $f (export "f") (param $n i32) (result i64)
                (local $i i32) (local $l i64) (local $s f32) (local $d f64) (local $r funcref) {{string.Concat(Enumerable.Repeat("(local i32)", more))}}
                (local.set $r (ref.func $f))
                i64.const 7
                f64.const 0.5
                i32.const 0
                (loop $next (param i32) (result i32)
                  (local.set $l (i64.add (local.get $l) (i64.const 0x100000001)))
                  (local.set $s (f32.add (local.get $s) (f32.const 1)))
                  (local.set $d (f64.add (local.get $d) (f64.const 0.25)))
                  (i32.store (i32.const 0) (i32.add (i32.load (i32.const 0)) (i32.const 3)))
                  i32.const 2 i32.add
                  (br_if $next (i32.lt_u (local.tee $i (i32.add (local.get $i) (i32.const 1))) (local.get $n))))
                i64.extend_i32_u
                local.set $l_total
                i64.trunc_f64_s local.get $l_total i64.add i64.add
                local.get $l i64.add
                (i64.trunc_f32_s (local.get $s)) i64.add
                (i64.trunc_f64_s (local.get $d)) i64.add
                (i64.extend_i32_u (i32.load (i32.const 0))) i64.add
                (i64.extend_i32_u (ref.is_null (local.get $r))) i64.add))
            """.Replace("(local $r funcref)", "(local $r funcref) (local $l_total i64)");
        WasmStore interpreter = Store(WasmExecutionMode.InterpreterOnly);
        WasmStore compiled = atLoops ? AtLoops() : Store(WasmExecutionMode.Eager);
        WasmInstance expected = Wat.Load(text, store: interpreter);
        WasmInstance actual = Wat.Load(text, store: compiled);

        Assert.Equal(expected.Call("f", 100_000), actual.Call("f", 100_000));
        Assert.Equal(interpreter.RemainingWork, compiled.RemainingWork);
        var code = actual.GetFunction("f").Code!.Tiering;
        Assert.NotNull(atLoops ? code.Loops![0]?.Body : code.Entry.Body);

        // Running out stops both at the same turn.
        interpreter.RemainingWork = compiled.RemainingWork = 54_321;
        Assert.Equal(WasmLimitKind.Work, Assert.Throws<WasmLimitException>(() => expected.Call("f", 100_000)).Kind);
        Assert.Equal(WasmLimitKind.Work, Assert.Throws<WasmLimitException>(() => actual.Call("f", 100_000)).Kind);
        Assert.Equal(interpreter.RemainingWork, compiled.RemainingWork);
        interpreter.RemainingWork = compiled.RemainingWork = 1000;
        Assert.Equal(expected.Call("f", 0), actual.Call("f", 0));
    }

    [Fact]
    public void DeepRecursionContinuesInTheInterpreter()
    {
        WasmStore store = Store(WasmExecutionMode.Eager, new WasmLimits { MaxCallDepth = 100_000 });
        WasmInstance instance = Wat.Load(Loops, store: store);
        Assert.Equal(90_000, instance.Call("down", 90_000).AsInt32());
        Assert.Equal(
            WasmLimitKind.CallDepth, Assert.Throws<WasmLimitException>(() => instance.Call("down", 100_000)).Kind);
        Assert.Equal(7, instance.Call("down", 7).AsInt32());
    }

    [Fact]
    public void VeryLargeFunctionsStayInterpreted()
    {
        string body = string.Concat(Enumerable.Repeat("local.get 0 i32.const 1 i32.add local.set 0 ", 6000));
        WasmInstance instance = Wat.Load(
            $"(module (func (export \"f\") (param i32) (result i32) {body} local.get 0))", store: Store(WasmExecutionMode.Eager));
        Assert.Equal(6000, instance.Call("f", 0).AsInt32());
        Assert.Null(instance.GetFunction("f").Compiled);
    }

    [Fact]
    public void EveryInstanceThatUsesCompiledCodePaysForIt()
    {
        WasmStore store = Store(WasmExecutionMode.Eager);
        WasmModule module = WasmModule.Compile(WasmText.ToBinary(Loops));
        WasmInstance first = store.Instantiate(module);
        first.GetFunction("down").Invoke(1);
        long one = store.CompiledBytes;
        Assert.True(one > 0);

        // The compiled method itself belongs to the module, so a second instance shares it.
        WasmInstance second = store.Instantiate(module);
        second.GetFunction("down").Invoke(1);
        Assert.Same(first.GetFunction("down").Compiled, second.GetFunction("down").Compiled);
        Assert.Equal(2 * one, store.CompiledBytes);
    }

    [Fact]
    public void CompiledCodeIsCollectedWithItsModule()
    {
        WeakReference method = CompileAndDrop();
        for (int i = 0; i < 10 && method.IsAlive; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        Assert.False(method.IsAlive);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference CompileAndDrop()
    {
        WasmInstance instance = Wat.Load(Loops, store: Store(WasmExecutionMode.Eager));
        instance.Call("down", 1);
        return new WeakReference(instance.GetFunction("down").Compiled!.Method);
    }

    [Fact]
    public void BackgroundCompilingTakesOverWhenReady()
    {
        var store = new WasmStore { ExecutionMode = WasmExecutionMode.Auto, CallThreshold = 2 };
        WasmInstance instance = Wat.Load(Loops, store: store);
        for (int i = 0; i < 1000 && instance.GetFunction("down").Compiled is null; i++)
        {
            Assert.Equal(3, instance.Call("down", 3).AsInt32());
            Thread.Sleep(1);
        }

        Assert.NotNull(instance.GetFunction("down").Compiled);
        Assert.Equal(3, instance.Call("down", 3).AsInt32());
    }

    [Fact]
    public void AFunctionGetsFewEntriesAtItsLoops()
    {
        // One loop in each arm, so that every call runs a loop that no compiled code has taken over.
        const int Count = 12;
        string arms = string.Concat(Enumerable.Range(0, Count).Select(i =>
            $"local.get 0 i32.const {i} i32.eq if loop local.get 1 i32.const 1 i32.add local.tee 1 i32.const 100 i32.lt_u br_if 0 end end "));
        WasmInstance instance = Wat.Load(
            $"(module (func (export \"f\") (param i32) (result i32) (local i32) {arms} local.get 1))", store: AtLoops());
        for (int i = 0; i < Count; i++)
        {
            Assert.Equal(100, instance.Call("f", i).AsInt32());
        }

        var units = instance.GetFunction("f").Code!.Tiering.Loops!;
        Assert.Equal(WasmStore.MaxLoopEntries, units.Count(u => u?.Body is not null));
    }

    // Each target of the table would move or return hundreds of values: far more IL than the module is large.
    [Fact]
    public void ABranchTableThatWouldGrowHugeStaysInterpreted()
    {
        string results = string.Concat(Enumerable.Repeat(" i32", 500));
        string labels = string.Concat(Enumerable.Repeat(" 0", 30_000));
        WasmInstance instance = Wat.Load(
            $"(module (func $values (result{results}) unreachable) "
            + $"(func (export \"f\") (param i32) (result{results}) call $values local.get 0 br_table{labels}))",
            store: Store(WasmExecutionMode.Eager));
        long before = GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal(WasmTrapKind.Unreachable, instance.Trap("f", 0));
        Assert.True(GC.GetAllocatedBytesForCurrentThread() - before < 64 << 20);
        Assert.Null(instance.GetFunction("f").Compiled);
    }

    [Fact]
    public void CompiledCodeTakesNothingFromWhatTheModuleMayUse()
    {
        string body = string.Concat(Enumerable.Repeat("global.get 0 i32.const 1 i32.add global.set 0 ", 100));
        string functions = string.Concat(Enumerable.Range(0, 500).Select(i => $"(func (export \"f{i}\") {body})"));
        WasmModule module = WasmModule.Compile(WasmText.ToBinary(
            $"(module (memory (export \"m\") 1) (global (mut i32) (i32.const 0)) {functions} "
            + "(func (export \"grow\") (param i32) (result i32) local.get 0 memory.grow))"));
        var limits = new WasmLimits { MaxStoreBytes = 8 << 20 };
        WasmStore interpreter = Store(WasmExecutionMode.InterpreterOnly, limits);
        WasmStore eager = Store(WasmExecutionMode.Eager, limits);
        WasmInstance expected = interpreter.Instantiate(module);
        WasmInstance actual = eager.Instantiate(module);
        for (int i = 0; i < 500; i++)
        {
            expected.Call($"f{i}");
            actual.Call($"f{i}");
        }

        Assert.True(eager.CompiledBytes > 0);
        Assert.True(eager.CompiledBytes <= limits.MaxStoreBytes / 8);
        Assert.Equal(interpreter.AllocatedBytes, eager.AllocatedBytes);
        Assert.Null(actual.GetFunction("f499").Compiled);
        Assert.Equal(expected.Call("grow", 60), actual.Call("grow", 60));
    }

    [Fact]
    public void NothingIsCompiledThatHasNotBeenPaidFor()
    {
        WasmStore store = Store(WasmExecutionMode.Eager, new WasmLimits { MaxStoreBytes = 96 << 10 });
        WasmInstance instance = Wat.Load("(module (func (export \"f\") (result i32) i32.const 7))", store: store);
        Assert.Equal(7, instance.Call("f").AsInt32());
        Assert.False(instance.GetFunction("f").Code!.Tiering.Entry.Requested);
        Assert.Equal(0, store.CompiledBytes);
    }

    [Fact]
    public void AStoreHasOnlySoManyCompilationsWaiting()
    {
        var store = new WasmStore { ExecutionMode = WasmExecutionMode.Auto, CompileInBackground = true, CallThreshold = 1 };
        WasmInstance instance = Wat.Load("(module (func (export \"f\") (result i32) i32.const 7))", store: store);
        store.Requests.Waiting = CompileRequests.MaxWaiting;
        Assert.Equal(7, instance.Call("f").AsInt32());
        Assert.False(instance.GetFunction("f").Code!.Tiering.Entry.Requested);
        Assert.Equal(0, store.CompiledBytes);
    }

    [Fact]
    public void AFunctionThatTakesAReferenceToAFunctionIsCompiled()
    {
        WasmInstance instance = Wat.Load(
            "(module (table 1 funcref) (func $g) (elem declare func $g) "
            + "(func (export \"f\") i32.const 0 ref.func $g table.set 0))",
            store: Store(WasmExecutionMode.Eager));
        instance.Call("f");
        Assert.NotNull(instance.GetFunction("f").Compiled);
    }

    private const string Calls = """
        (module
          (type $unary (func (param i32) (result i32)))
          (type $pair (func (param i32 i64) (result i32 i64)))
          (table funcref (elem $even $odd $swap))
          (func $even (param i32) (result i32)
            (if (result i32) (i32.eqz (local.get 0)) (then (i32.const 1))
              (else (call $odd (i32.sub (local.get 0) (i32.const 1))))))
          (func $odd (param i32) (result i32)
            (if (result i32) (i32.eqz (local.get 0)) (then (i32.const 0))
              (else (call_indirect (type $unary) (i32.sub (local.get 0) (i32.const 1)) (i32.const 0)))))
          (func $swap (param i32 i64) (result i32 i64)
            (i32.wrap_i64 (local.get 1)) (i64.extend_i32_u (local.get 0)))
          (func $many (param i32 i64 f32 f64 i32 i64 f32 f64 i32 i64 f32 f64 i32) (result f64)
            (f64.add (f64.promote_f32 (local.get 10)) (f64.add (local.get 11) (f64.convert_i32_s (local.get 12)))))
          (func $more (param i32 i32 i32 i32 i32 i32 i32 i32 i32 i32 i32 i32 i32 i32) (result i32)
            (i32.add (local.get 0) (local.get 13)))
          (func $keep (param externref funcref) (result externref) (local.get 0))
          (func (export "f") (param $n i32) (result i64) (local $s i64) (local $i i32)
            (loop $l
              (call_indirect (type $pair) (local.get $i) (local.get $s) (i32.const 2))
              (local.set $s) (drop)
              (local.set $s (i64.add (local.get $s) (i64.extend_i32_u (call $even (local.get $i)))))
              (local.set $s (i64.add (local.get $s) (i64.trunc_f64_s (call $many
                (i32.const 1) (i64.const 2) (f32.const 3) (f64.const 4) (i32.const 5) (i64.const 6) (f32.const 7)
                (f64.const 8) (i32.const 9) (i64.const 10) (f32.const 11) (f64.const 12) (local.get $i)))))
              (local.set $s (i64.add (local.get $s) (i64.extend_i32_u (call $more
                (local.get $i) (i32.const 0) (i32.const 0) (i32.const 0) (i32.const 0) (i32.const 0) (i32.const 0)
                (i32.const 0) (i32.const 0) (i32.const 0) (i32.const 0) (i32.const 0) (i32.const 0) (i32.const 7)))))
              (drop (call $keep (ref.null extern) (ref.null func)))
              (br_if $l (i32.lt_u (local.tee $i (i32.add (local.get $i) (i32.const 1))) (local.get $n))))
            (local.get $s))
          (func (export "bad") (param i32) (result i32)
            (call_indirect (type $unary) (i32.const 1) (local.get 0))))
        """;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CallsBetweenCompiledFunctionsCountAndTrapAsInTheInterpreter(bool atLoops)
    {
        WasmStore interpreter = Store(WasmExecutionMode.InterpreterOnly);
        WasmStore compiled = atLoops ? AtLoops() : Store(WasmExecutionMode.Eager);
        WasmInstance expected = Wat.Load(Calls, store: interpreter);
        WasmInstance actual = Wat.Load(Calls, store: compiled);
        for (int i = 0; i < 3; i++)
        {
            Assert.Equal(expected.Call("f", 40), actual.Call("f", 40));
            Assert.Equal(interpreter.RemainingWork, compiled.RemainingWork);
        }

        foreach (int element in (ReadOnlySpan<int>)[2, 3])
        {
            Assert.Equal(expected.Trap("bad", element), actual.Trap("bad", element));
        }
    }

    // Direct calls go deep on the host stack: the estimate and the looks at what is left must keep a small
    // thread from running out, also after a climb through other frames.
    [Theory]
    [InlineData(256 << 10)]
    [InlineData(384 << 10)]
    [InlineData(1 << 20)]
    [InlineData(8 << 20)]
    public void DirectRecursionStaysWithinTheThreadsStack(int stackBytes)
    {
        string wide = string.Concat(Enumerable.Range(1, 60).Select(i => $"(local.set {i} (i32.add (local.get 0) (i32.const {i}))) "));
        string sum = string.Concat(Enumerable.Range(1, 60).Select(i => $"local.get {i} i32.add "));
        string locals = string.Concat(Enumerable.Repeat(" i32", 60));
        string text = $"(module (import \"h\" \"h\" (func $h)) (func $thin (export \"thin\") (param i32) (result i32) "
            + "(if (result i32) (local.get 0) (then (call $thin (i32.sub (local.get 0) (i32.const 1)))) (else (call $h) (i32.const 0)))) "
            + $"(func $wide (export \"wide\") (param i32) (result i32) (local{locals}) {wide}"
            + "(if (result i32) (local.get 0) (then (call $wide (i32.sub (local.get 0) (i32.const 1)))) (else (call $h) (i32.const 0))) "
            + $"{sum}))";
        var limits = new WasmLimits { MaxCallDepth = 50_000 };
        WasmInstance Load(WasmExecutionMode mode)
        {
            WasmStore store = Store(mode, limits);
            return Wat.Load(text, new WasmImports().Add("h", "h", store.CreateFunction(() => { })), store);
        }

        int expected = Load(WasmExecutionMode.InterpreterOnly).Call("wide", 20_000).AsInt32();
        int thin = 0;
        int actual = 0;
        OnThread(stackBytes, () =>
        {
            WasmInstance instance = Load(WasmExecutionMode.Eager);
            thin = instance.Call("thin", 20_000).AsInt32();
            actual = instance.Call("wide", 20_000).AsInt32();
        });
        Assert.Equal(0, thin);
        Assert.Equal(expected, actual);
    }

    // A compiled function and one that stays interpreted, calling each other: each turn from the one to the other
    // could take host stack. It must not, past a few, whatever the thread has and whenever code gets compiled.
    [Theory]
    [InlineData(256 << 10)]
    [InlineData(384 << 10)]
    [InlineData(1 << 20)]
    [InlineData(8 << 20)]
    public void CallsThatAlternateBetweenTiersDoNotTakeMoreStackTheDeeperTheyGo(int stackBytes)
    {
        const string Deeper = "(if (result i32) (local.get 0) (then (call {0} (i32.sub (local.get 0) (i32.const 1)))) (else (call $h) (i32.const 7)))";
        string text = "(module (import \"h\" \"h\" (func $h)) "
            + $"(func $a (export \"a\") (param i32) (result i32) {string.Format(CultureInfo.InvariantCulture, Deeper, "$b")}) "
            + $"(func $b (param i32) (result i32) (block $x (try_table (catch_all $x))) {string.Format(CultureInfo.InvariantCulture, Deeper, "$a")}))";
        OnThread(stackBytes, () =>
        {
            WasmStore store = Store(WasmExecutionMode.Eager, new WasmLimits { MaxCallDepth = 50_000 });
            WasmInstance instance = Wat.Load(text, new WasmImports().Add("h", "h", store.CreateFunction(() => { })), store);
            Assert.Equal(7, instance.Call("a", 20_000).AsInt32());
            Assert.NotNull(instance.GetFunction("a").Compiled);
        });
    }

    // The same between compiled functions that call each other through the store, having too many parameters for
    // a direct method.
    [Theory]
    [InlineData(256 << 10)]
    [InlineData(384 << 10)]
    [InlineData(1 << 20)]
    public void RecursionThroughTheStoreEndsAboveTheHostsNeeds(int stackBytes)
    {
        string parameters = string.Concat(Enumerable.Repeat(" i32", 14));
        string rest = string.Concat(Enumerable.Range(1, 13).Select(i => $"(local.get {i}) "));
        string text = $"(module (import \"h\" \"h\" (func $h)) (func $a (export \"a\") (param{parameters}) (result i32) "
            + $"(if (result i32) (local.get 0) (then (call $a (i32.sub (local.get 0) (i32.const 1)) {rest})) (else (call $h) (i32.const 7)))))";
        OnThread(stackBytes, () =>
        {
            WasmStore store = Store(WasmExecutionMode.Eager, new WasmLimits { MaxCallDepth = 50_000 });
            WasmInstance instance = Wat.Load(text, new WasmImports().Add("h", "h", store.CreateFunction(() => { })), store);
            var arguments = new WasmValue[14];
            Array.Fill(arguments, (WasmValue)0);
            arguments[0] = 20_000;
            Assert.Equal(7, instance.Call("a", arguments).AsInt32());
        });
    }

    // An exception that leaves a thread ends the test process: it is brought back and thrown here.
    private static void OnThread(int stackBytes, Action action)
    {
        Exception? error = null;
        var thread = new Thread(() => error = Record.Exception(action), stackBytes);
        thread.Start();
        thread.Join();
        Assert.Null(error);
    }

    [Theory]
    [InlineData("i32")]
    [InlineData("i64")]
    [InlineData("f32")]
    [InlineData("f64")]
    [InlineData("funcref")]
    public void AFunctionWithAResultThatEndsUnreachableIsCompiled(string type)
    {
        WasmInstance instance = Wat.Load(
            $"(module (func (export \"f\") (result {type}) unreachable))", store: Store(WasmExecutionMode.Eager));
        Assert.Equal(WasmTrapKind.Unreachable, instance.Trap("f"));
        Assert.NotNull(instance.GetFunction("f").Compiled);
    }
}

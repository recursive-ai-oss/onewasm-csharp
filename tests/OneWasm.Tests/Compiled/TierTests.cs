using System.Runtime.CompilerServices;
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
    [InlineData("(param v128)")]
    [InlineData("(local v128)")]
    [InlineData("v128.const i64x2 0 0 drop")]
    public void WhatCannotBeCompiledYetStaysInterpreted(string body)
    {
        WasmStore store = Store(WasmExecutionMode.Eager);
        WasmInstance instance = Wat.Load($"(module (func (export \"f\") {body}))", store: store);
        WasmValue[] arguments = [.. instance.GetFunction("f").FunctionType.Parameters.Select(WasmValue.Default)];
        instance.Call("f", arguments);
        Assert.Null(instance.GetFunction("f").Compiled);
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
        Assert.NotNull(atLoops ? code.Loops![1] ?? code.Loops[0] : code.Body);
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
    public void CompiledCodeIsChargedAndLeftOutWhenTheStoreIsFull()
    {
        WasmStore interpreter = Store(WasmExecutionMode.InterpreterOnly);
        WasmStore eager = Store(WasmExecutionMode.Eager);
        WasmModule module = WasmModule.Compile(WasmText.ToBinary(Loops));
        interpreter.Instantiate(module).GetFunction("down").Invoke(1);
        WasmInstance first = eager.Instantiate(module);
        first.GetFunction("down").Invoke(1);
        Assert.True(eager.AllocatedBytes > interpreter.AllocatedBytes);

        // Room for what interpreting takes and no more.
        WasmStore full = Store(WasmExecutionMode.Eager, new WasmLimits { MaxStoreBytes = interpreter.AllocatedBytes });
        WasmInstance second = full.Instantiate(module);
        Assert.Equal(1, second.Call("down", 1).AsInt32());
        Assert.Null(second.GetFunction("down").Compiled);

        // The compiled method itself belongs to the module, so a second instance shares it.
        WasmInstance third = eager.Instantiate(module);
        third.GetFunction("down").Invoke(1);
        Assert.Same(first.GetFunction("down").Compiled, third.GetFunction("down").Compiled);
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
}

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

    private static WasmStore Store(WasmCompilation compilation, WasmLimits? limits = null) =>
        new(limits) { Compilation = compilation, CompileInBackground = false };

    // Only loop headers compile, from the first turn.
    private static WasmStore AtLoops() => new()
    {
        Compilation = WasmCompilation.Auto,
        CompileInBackground = false,
        CallThreshold = int.MaxValue,
        LoopThreshold = 0,
    };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CompiledCodeGivesTheSameResultsAndWork(bool atLoops)
    {
        WasmStore interpreter = Store(WasmCompilation.InterpreterOnly);
        WasmStore compiled = atLoops ? AtLoops() : Store(WasmCompilation.Eager);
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
        WasmStore store = Store(WasmCompilation.Eager, new WasmLimits { MaxCallDepth = 100_000 });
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
            $"(module (func (export \"f\") (param i32) (result i32) {body} local.get 0))", store: Store(WasmCompilation.Eager));
        Assert.Equal(6000, instance.Call("f", 0).AsInt32());
        Assert.Null(instance.GetFunction("f").Compiled);
    }

    [Fact]
    public void CompiledCodeIsChargedAndLeftOutWhenTheStoreIsFull()
    {
        WasmStore interpreter = Store(WasmCompilation.InterpreterOnly);
        WasmStore eager = Store(WasmCompilation.Eager);
        WasmModule module = WasmModule.Compile(WasmText.ToBinary(Loops));
        interpreter.Instantiate(module).GetFunction("down").Invoke(1);
        WasmInstance first = eager.Instantiate(module);
        first.GetFunction("down").Invoke(1);
        Assert.True(eager.AllocatedBytes > interpreter.AllocatedBytes);

        // Room for what interpreting takes and no more.
        WasmStore full = Store(WasmCompilation.Eager, new WasmLimits { MaxStoreBytes = interpreter.AllocatedBytes });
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
        WasmInstance instance = Wat.Load(Loops, store: Store(WasmCompilation.Eager));
        instance.Call("down", 1);
        return new WeakReference(instance.GetFunction("down").Compiled!.Method);
    }

    [Fact]
    public void BackgroundCompilingTakesOverWhenReady()
    {
        var store = new WasmStore { Compilation = WasmCompilation.Auto, CallThreshold = 2, LoopThreshold = 10 };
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

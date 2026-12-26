using System.Runtime.CompilerServices;
using RecursiveAI.OneWasm.Runtime.Compiled;
using RecursiveAI.OneWasm.Runtime.Interpreter;
using RecursiveAI.OneWasm.Text;

namespace RecursiveAI.OneWasm.Tests.Compiled;

public class HugeFunctionTests
{
    internal static string Repeat(string text, int count) => string.Concat(Enumerable.Repeat(text + " ", count));

    // Code for unoptimised methods has up to twice the IL of other code, and a store pays for that before it is made.
    [Fact]
    public void TheStorePaysForAllTheCodeOfAHugeFunction()
    {
        Assert.SkipUnless(Emitter.KnowsUnoptimisedFrames, "No bound of its own for this runtime.");
        (WasmModule module, WasmInstance instance) = Run(new WasmStore { ExecutionMode = WasmExecutionMode.Eager });

        Assert.All(instance.CompiledCharges, paid => Assert.Equal(paid.Key.Body!.Bytes, paid.Value));
        CompiledBody huge = Assert.Single(instance.CompiledCharges, paid => paid.Key.Body!.Unoptimised).Key.Body!;
        int length = module.Data.Bodies[1].Length;
        int slots = Translator.Translate(module.Data, 1).FrameSlots;
        int optimised = CompiledBody.Cost(CompiledBody.MaxIl(length, slots));
        Assert.True(huge.Bytes > optimised, $"{huge.Bytes} bytes of code, {optimised} for optimised code");

        // A store with room for the code itself, but not for the most it might have come to, does not have it made.
        // Stores have an eighth of their memory limit for code.
        (_, WasmInstance small) = Run(new WasmStore(new WasmLimits { MaxStoreBytes = 8L * huge.Bytes })
        {
            ExecutionMode = WasmExecutionMode.Eager,
        });
        Assert.DoesNotContain(small.CompiledCharges, paid => paid.Key.Body is null or { Unoptimised: true });
    }

    // Calls that carry values make much IL for their size; the nops keep it inside what a function may become.
    private static (WasmModule, WasmInstance) Run(WasmStore store)
    {
        string types = Repeat("i32", 4);
        WasmModule module = WasmModule.Compile(WasmText.ToBinary($"""
            (module
              (func $g (param {types}) (result {types}) unreachable)
              (func (export "f") {Repeat("(i32.const 0)", 4)} {Repeat("(call $g)", 700)} {Repeat("nop", 4000)}
                {Repeat("drop", 4)}))
            """));
        WasmInstance instance = store.Instantiate(module, new WasmImports());
        Assert.Throws<WasmTrapException>(() => instance.GetFunction("f").Invoke());
        return (module, instance);
    }

    // A function that mostly works on memory would run slower unoptimised than interpreted.
    [Theory]
    [InlineData(0, false)]
    [InlineData(200, true)]
    public void AHugeFunctionIsCompiledOnlyIfItCallsOften(int calls, bool compiled)
    {
        Assert.SkipUnless(Emitter.KnowsUnoptimisedFrames, "No bound of its own for this runtime.");
        WasmModule module = WasmModule.Compile(WasmText.ToBinary($"""
            (module
              (memory 1)
              (func $g)
              (func (param i32) {Repeat("(drop (i32.load (local.get 0)))", 3000)} {Repeat("(call $g)", calls)}))
            """));

        CompiledBody? body = IlCompiler.Compile(module.Data, 1, Translator.Translate(module.Data, 1), -1);

        Assert.Equal(compiled, body is { Unoptimised: true });
        Assert.Equal(compiled, body is not null);
    }

    // A function compiled on the calling thread and refused is not asked about again.
    [Fact]
    public void TheStoreGetsBackWhatItPaidForCodeThatWasRefused()
    {
        Assert.SkipUnless(RuntimeFeature.IsDynamicCodeCompiled, "Nothing is compiled.");
        WasmModule module = WasmModule.Compile(WasmText.ToBinary($"""
            (module (memory 1) (func (export "f") {Repeat("(drop (i32.load (i32.const 0)))", 7000)}))
            """));
        var store = new WasmStore { ExecutionMode = WasmExecutionMode.Eager };
        WasmInstance instance = store.Instantiate(module, new WasmImports());

        instance.GetFunction("f").Invoke();

        Assert.True(instance.Functions[0].NotCompilable);
        Assert.Empty(instance.CompiledCharges);
    }
}

// Timed, so it runs while no other test does: beside them a busy machine alone could take it past its bound.
[CollectionDefinition(nameof(HugeFunctionStopTests), DisableParallelization = true)]
[Collection(nameof(HugeFunctionStopTests))]
public class HugeFunctionStopTests
{
    // With no room for its code a function is asked about at every call, which must not cost by its size.
    [Fact]
    public void AHugeFunctionWithNoRoomForItsCodeStopsOnTime()
    {
        // Branch table targets make the most instructions of a body for its bytes. An eighth of the limit on the
        // store's memory, the allowance for code, is less than the function might come to.
        WasmModule module = WasmModule.Compile(WasmText.ToBinary($"""
            (module
              (func $big (param i32)
                (if (local.get 0) (then {HugeFunctionTests.Repeat($"(block (br_table {HugeFunctionTests.Repeat("0", 60_000)} (local.get 0)))", 11)})))
              (func (export "f") (loop (call $big (i32.const 0)) (br 0))))
            """));
        // Stopped as a script engine stops it: a look at the clock at a checkpoint, every 100,000 units.
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var store = new WasmStore(new WasmLimits { MaxStoreBytes = 12 << 20 })
        {
            ExecutionMode = WasmExecutionMode.Eager,
            CheckpointInterval = 100_000,
            Checkpoint = () =>
            {
                if (watch.ElapsedMilliseconds > 100)
                {
                    throw new TimeoutException();
                }
            },
        };
        WasmInstance instance = store.Instantiate(module, new WasmImports());

        Assert.Throws<TimeoutException>(() => instance.GetFunction("f").Invoke());

        Assert.True(watch.ElapsedMilliseconds < 3000, $"stopped after {watch.ElapsedMilliseconds} ms");
    }
}

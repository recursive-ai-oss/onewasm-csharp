using RecursiveAI.OneWasm.Runtime.Compiled;
using RecursiveAI.OneWasm.Runtime.Interpreter;
using RecursiveAI.OneWasm.Text;

namespace RecursiveAI.OneWasm.Tests.Compiled;

public class HugeChargeTests
{
    // Code for unoptimised methods can come to more than a store pays ahead of compiling, and is then paid in full.
    [Fact]
    public void TheStorePaysForAllTheCodeOfAHugeFunction()
    {
        Assert.SkipUnless(Emitter.KnowsUnoptimisedFrames, "No bound of its own for this runtime.");

        // Calls that carry values make much IL for their size; the nops keep it inside what a function may become.
        static string Repeat(string text, int count) => string.Concat(Enumerable.Repeat(text + " ", count));
        string types = Repeat("i32", 4);
        WasmModule module = WasmModule.Compile(WasmText.ToBinary($"""
            (module
              (func $g (param {types}) (result {types}) unreachable)
              (func (export "f") {Repeat("(i32.const 0)", 4)} {Repeat("(call $g)", 700)} {Repeat("nop", 4000)}
                {Repeat("drop", 4)}))
            """));
        var store = new WasmStore { ExecutionMode = WasmExecutionMode.Eager };
        WasmInstance instance = store.Instantiate(module, new WasmImports());
        Assert.Throws<WasmTrapException>(() => instance.GetFunction("f").Invoke());

        Assert.All(instance.CompiledCharges, paid => Assert.Equal(paid.Key.Body!.Bytes, paid.Value));
        CompiledBody huge = Assert.Single(instance.CompiledCharges, paid => paid.Key.Body!.Unoptimised).Key.Body!;
        int length = module.Data.Bodies[1].Length;
        int ahead = CompiledBody.Cost(CompiledBody.MaxIl(length, Translator.Translate(module.Data, 1).FrameSlots));
        Assert.True(huge.Bytes > ahead, $"{huge.Bytes} bytes of code, {ahead} paid ahead");
    }
}

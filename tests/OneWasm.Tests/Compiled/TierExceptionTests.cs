using RecursiveAI.OneWasm.Tests.Runtime;

namespace RecursiveAI.OneWasm.Tests.Compiled;

/// <summary>Functions that handle or throw exceptions are interpreted; exceptions cross the compiled ones between.</summary>
public class TierExceptionTests
{
    private const string Module = """
        (module
          (tag $e (export "e") (param i32))
          (func $throw (param i32) (result i32) (throw $e (local.get 0)))
          (func $deeper (param i32) (result i32) (call $throw (local.get 0)))
          (func $middle (export "middle") (param i32) (result i32) (call $deeper (local.get 0)))
          (func $outer (param i32) (result i32) (call $middle (local.get 0)))
          (func $looping (export "looping") (param $n i32) (result i32) (local $i i32)
            (loop $l
              (local.set $i (i32.add (local.get $i) (i32.const 1)))
              (br_if $l (i32.lt_u (local.get $i) (i32.const 20))))
            (call $outer (local.get $n)))
          (func (export "catch") (param i32) (result i32)
            (block $h (result i32)
              (try_table (result i32) (catch $e $h) (call $outer (local.get 0)))))
          (func (export "catchLoop") (param i32) (result i32)
            (block $h (result i32)
              (try_table (result i32) (catch $e $h) (call $looping (local.get 0))))))
        """;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExceptionsCrossCompiledFramesAtTheSameCost(bool atLoops)
    {
        var interpreter = new WasmStore { ExecutionMode = WasmExecutionMode.InterpreterOnly };
        var compiled = atLoops
            ? new WasmStore { CallThreshold = int.MaxValue, CompileLoopsAtOnce = true, CompileInBackground = false, ExecutionMode = WasmExecutionMode.Auto }
            : new WasmStore { ExecutionMode = WasmExecutionMode.Eager };
        WasmInstance expected = Wat.Load(Module, store: interpreter);
        WasmInstance actual = Wat.Load(Module, store: compiled);

        for (int i = 1; i < 4; i++)
        {
            Assert.Equal(i, expected.Call("catch", i).AsInt32());
            Assert.Equal(i, actual.Call("catch", i).AsInt32());
            Assert.Equal(i, expected.Call("catchLoop", i).AsInt32());
            Assert.Equal(i, actual.Call("catchLoop", i).AsInt32());
            foreach (string name in (ReadOnlySpan<string>)["middle", "looping"])
            {
                Assert.Throws<WasmThrownException>(() => expected.Call(name, i));
                Assert.Throws<WasmThrownException>(() => actual.Call(name, i));
            }

            Assert.Equal(interpreter.RemainingWork, compiled.RemainingWork);
        }
    }
}

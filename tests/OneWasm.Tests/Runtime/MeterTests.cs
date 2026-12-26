namespace RecursiveAI.OneWasm.Tests.Runtime;

/// <summary>A meter is told the same whichever tier runs the code.</summary>
public class MeterTests
{
    private const string Thrower = "(module (tag $e (export \"e\")) (func (export \"thrower\") (throw $e)))";

    private const string Guest = """
        (module
          (import "b" "thrower" (func $t))
          (import "b" "e" (tag $e))
          (memory 1)
          (type $box (struct (field i64)))
          (func $g (call $t))
          (func (export "caught") (block $h (try_table (catch $e $h) (call $g))))
          (func (export "kept") (block $h (result exnref) (try_table (catch_all_ref $h) (call $g)) (unreachable)) (drop))
          (func (export "leaves") (call $g))
          (func (export "work") (param $n i32)
            (drop (memory.grow (i32.const 1)))
            (loop $l
              (drop (struct.new_default $box))
              (br_if $l (local.tee $n (i32.sub (local.get $n) (i32.const 1)))))))
        """;

    private static (string Memory, long Work) Meter(WasmExecutionMode mode)
    {
        var store = new WasmStore { ExecutionMode = mode };
        var memory = new List<long>();
        long work = 0;
        store.SetMeter(units => work += units, memory.Add);
        WasmInstance thrower = Wat.Load(Thrower, store: store);
        var imports = new WasmImports();
        imports.Add("b", "thrower", thrower.GetFunction("thrower"));
        imports.Add("b", "e", thrower.Exports.Single(x => x.Name == "e").Value);
        WasmInstance guest = Wat.Load(Guest, imports, store);
        for (int i = 0; i < 3; i++)
        {
            guest.Call("caught");
            guest.Call("kept");
            Assert.Throws<WasmThrownException>(() => guest.Call("leaves"));
            guest.GetFunction("work").Invoke(20_000);
        }

        return (string.Join(' ', memory), work);
    }

    [Fact]
    public void TheTiersTellAMeterTheSame() =>
        Assert.Equal(Meter(WasmExecutionMode.InterpreterOnly), Meter(WasmExecutionMode.Eager));

    [Fact]
    public void AMeterIsToldAMemorysSizeAndNotTheRoomKeptToGrowInto()
    {
        var store = new WasmStore { ExecutionMode = WasmExecutionMode.InterpreterOnly };
        var told = new List<long>();
        store.SetMeter(_ => { }, told.Add);
        WasmInstance instance = Wat.Load(
            "(module (memory 64) (func (export \"g\") (drop (memory.grow (i32.const 1)))))", store: store);

        // The first call translates the function, which is charged too.
        instance.Call("g");
        told.Clear();
        for (int i = 0; i < 40; i++)
        {
            instance.Call("g");
        }

        Assert.Equal(Enumerable.Repeat(65536L, 40), told);
    }
}

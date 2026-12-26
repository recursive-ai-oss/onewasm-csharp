namespace RecursiveAI.OneWasm.Tests.Runtime;

public class SpareOrderTests
{
    // What a meter and a checkpoint are told, in order, over four growths: with room kept and without.
    [Theory]
    [InlineData("interpreted")]
    [InlineData("host")]
    public void TheCallsComeInTheSameOrderWithRoomAndWithout(string by)
    {
        var runs = new List<List<string>>();
        foreach (long limit in (ReadOnlySpan<long>)[2L << 30, 1006L * 65536])
        {
            var store = new WasmStore(new WasmLimits { MaxStoreBytes = limit }) { ExecutionMode = WasmExecutionMode.InterpreterOnly };
            WasmInstance instance = Wat.Load("(module (memory (export \"m\") 1000) (func (export \"g\") (drop (memory.grow (i32.const 1)))))", store: store);
            instance.Call("g");
            instance.Call("g");
            WasmMemory memory = instance.GetMemory("m");
            var told = new List<string>();
            store.SetMeter(w => told.Add("work"), b => told.Add("memory " + b));
            store.Checkpoint = () => told.Add("look");
            if (by == "host") { memory.Grow(1); } else { instance.Call("g"); }
            runs.Add(told);
        }

        Assert.Equal(runs[0], runs[1]);
    }
}

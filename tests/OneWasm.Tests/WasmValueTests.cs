namespace RecursiveAI.OneWasm.Tests;

public class WasmValueTests
{
    [Fact]
    public void FloatsKeepNaNPayloads()
    {
        float nan = BitConverter.UInt32BitsToSingle(0x7FC0_1234);
        WasmValue value = nan;
        Assert.Equal(WasmValueType.F32, value.Type);
        Assert.Equal(0x7FC0_1234u, BitConverter.SingleToUInt32Bits(value.AsSingle()));
    }
}

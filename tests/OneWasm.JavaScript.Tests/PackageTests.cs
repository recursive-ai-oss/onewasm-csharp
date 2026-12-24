using RecursiveAI.OneWasm.JavaScript;

namespace RecursiveAI.OneWasm.JavaScript.Tests;

public class PackageTests
{
    [Fact]
    public void EntryPointIsInThePackage() =>
        Assert.Equal("RecursiveAI.OneWasm.JavaScript", typeof(WasmJavaScript).Assembly.GetName().Name);
}

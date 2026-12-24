using RecursiveAI.OneWasm.Text;

namespace RecursiveAI.OneWasm.Tests.Runtime;

internal static class Wat
{
    public static WasmInstance Load(string text, WasmImports? imports = null, WasmStore? store = null) =>
        (store ?? new WasmStore()).Instantiate(WasmModule.Compile(WasmText.ToBinary(text)), imports);

    public static WasmValue Call(this WasmInstance instance, string name, params WasmValue[] arguments) =>
        instance.GetFunction(name).Invoke(arguments).SingleOrDefault();

    public static WasmTrapKind Trap(this WasmInstance instance, string name, params WasmValue[] arguments) =>
        Assert.Throws<WasmTrapException>(() => instance.Call(name, arguments)).Kind;
}

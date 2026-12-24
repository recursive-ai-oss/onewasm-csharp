using System.Runtime.CompilerServices;

namespace RecursiveAI.OneWasm.SpecTests;

/// <summary>
/// ONEWASM_COMPILATION=Eager (or InterpreterOnly) runs the whole project in that mode, so that every test
/// covers both tiers.
/// </summary>
internal static class CompilationFromEnvironment
{
    [ModuleInitializer]
    public static void Apply()
    {
        if (Enum.TryParse(Environment.GetEnvironmentVariable("ONEWASM_COMPILATION"), ignoreCase: true, out WasmCompilation mode))
        {
            WasmStore.DefaultCompilation = mode;
            WasmStore.ThrowOnCompileFailure = true;
        }
    }
}

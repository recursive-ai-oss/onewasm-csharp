using System.Runtime.CompilerServices;
using RecursiveAI.OneWasm.Runtime.Compiled;

namespace RecursiveAI.OneWasm.SpecTests;

/// <summary>
/// ONEWASM_COMPILATION=Eager (or InterpreterOnly) runs the whole project in that mode, so that every test
/// covers both tiers. ONEWASM_COMPILATION=Loops compiles only at loop headers, from a loop's first turn.
/// </summary>
internal static class CompilationFromEnvironment
{
    [ModuleInitializer]
    public static void Apply()
    {
        // ONEWASM_UNOPTIMISED=1 has every compiled function in the form that only huge ones take otherwise.
        IlCompiler.EmitAllAsUnoptimised = Environment.GetEnvironmentVariable("ONEWASM_UNOPTIMISED") == "1";

        if (Environment.GetEnvironmentVariable("ONEWASM_COMPILATION") == "Loops")
        {
            WasmStore.DefaultCallThreshold = int.MaxValue;
            WasmStore.DefaultCompileLoopsAtOnce = true;
            WasmStore.DefaultCompileInBackground = false;
            WasmStore.ThrowOnCompileFailure = true;
        }

        if (Enum.TryParse(Environment.GetEnvironmentVariable("ONEWASM_COMPILATION"), ignoreCase: true, out WasmExecutionMode mode))
        {
            WasmStore.DefaultExecutionMode = mode;
            WasmStore.ThrowOnCompileFailure = true;
        }
    }
}

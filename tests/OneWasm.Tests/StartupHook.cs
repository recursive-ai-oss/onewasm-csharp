using RecursiveAI.OneWasm.Tests.Compiled;
using RecursiveAI.OneWasm.Tests.Runtime;

// The runtime looks for exactly this name, outside any namespace, in an assembly named by DOTNET_STARTUP_HOOKS,
// and calls it before Main: this test assembly is its own worker for the cases that may end their process.
#pragma warning disable CA1050
internal static class StartupHook
#pragma warning restore CA1050
{
    public static void Initialize()
    {
        if (Environment.GetEnvironmentVariable(FrameCases.Variable) is { Length: > 0 })
        {
            FrameCases.Run(Console.Out);
            Console.Out.Flush();
            Environment.Exit(0);
        }

        if (Environment.GetEnvironmentVariable(MemoryGrowthTests.HeapVariable) is { Length: > 0 })
        {
            Console.Out.WriteLine(MemoryGrowthTests.GrowPastTheHeap());
            Console.Out.Flush();
            Environment.Exit(0);
        }

        if (Environment.GetEnvironmentVariable(StackCases.Variable) is { Length: > 0 } specification)
        {
            Console.Out.WriteLine(StackCases.Run(specification));
            Console.Out.Flush();
            Environment.Exit(0);
        }
    }
}

using RecursiveAI.OneWasm.SpecTests;

// The runtime looks for exactly this name, outside any namespace, in an assembly named by
// DOTNET_STARTUP_HOOKS, and calls it before Main. That makes this test assembly its own worker: each script
// runs in a process of its own, so one that hangs, overflows the stack or runs out of memory fails alone.
#pragma warning disable CA1050
internal static class StartupHook
#pragma warning restore CA1050
{
    public static void Initialize()
    {
        if (Environment.GetEnvironmentVariable(SpecSuite.ScriptVariable) is not { Length: > 0 } path)
        {
            return;
        }

        var script = Script.Parse(File.ReadAllText(path));
        var runner = new ScriptRunner(script, Environment.GetEnvironmentVariable(SpecSuite.LegacyVariable) == "1");
        for (int i = 0; i < script.Commands.Count; i++)
        {
            (Outcome outcome, string message) = runner.Run(script.Commands[i]);
            message = message.ReplaceLineEndings(" ").Replace('\t', ' ');
            Console.Out.WriteLine($"{i}\t{(int)outcome}\t{message[..Math.Min(message.Length, 200)]}");
            Console.Out.Flush();
        }

        Environment.Exit(0);
    }
}

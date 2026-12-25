using RecursiveAI.OneEcma;

namespace RecursiveAI.OneWasm.JavaScript.Tests;

/// <summary>Waits that end: a compile that never comes back fails its test after a minute, by name.</summary>
internal static class Waiting
{
    public static void Idle(this ScriptEngine engine) => Within(engine.RunUntilIdle);

    public static void Completions(this ScriptEngine engine) => Within(token => engine.RunHostCompletions(token));

    private static void Within(Action<CancellationToken> wait)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(60));
        wait(limit.Token);
    }
}

using RecursiveAI.OneEcma;

namespace RecursiveAI.OneWasm.JavaScript.Tests;

/// <summary>
/// Tests of OneEcma's wall clock. Only the script under test runs under it, in a budget of its own, so that how
/// long a machine takes to set an engine up does not matter.
/// </summary>
internal static class WallClock
{
    // Far beyond the wall clock. It ends a loop that the wall clock failed to stop, with another exception.
    private static readonly TimeSpan Backstop = TimeSpan.FromSeconds(60);

    /// <summary>
    /// An engine without a wall clock yet; <paramref name="setUp"/> prepares it, then <paramref name="script"/>
    /// has to be ended by one of half a second.
    /// </summary>
    public static void AssertStops(Action<ScriptEngine> setUp, string script, WasmExecutionMode mode = WasmExecutionMode.Auto)
    {
        var limits = new EngineLimits();
        var options = new WasmJavaScriptOptions
        {
            ExecutionMode = mode,
            Limits = WasmLimits.Default with { MaxExecutionTime = Backstop },
        };
        var engine = new ScriptEngine(new ScriptEngineOptions
        {
            Configure = e => WasmJavaScript.Install(e.MainRealm, options),
            Limits = limits,
        });
        setUp(engine);
        limits.WallClockMs = 500;

        JsLimitException stopped = Assert.Throws<JsLimitException>(() => engine.RunWithBudget(
            () => engine.Evaluate(script, cancellationToken: TestContext.Current.CancellationToken)));

        Assert.Equal(LimitKind.WallClock, stopped.Kind);
    }
}

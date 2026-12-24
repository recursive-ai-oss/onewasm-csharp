namespace RecursiveAI.OneWasm.SpecTests;

/// <summary>Where the fetched suite is, and which of its tests are known to fail.</summary>
internal static class SpecSuite
{
    /// <summary>The environment variable naming the folder tools/spec-suite/fetch.sh filled.</summary>
    public const string LocationVariable = "ONEWASM_SPEC_SUITE";

    /// <summary>The suite folder, or null when it has not been fetched.</summary>
    public static string? Location =>
        Environment.GetEnvironmentVariable(LocationVariable) is { Length: > 0 } path && Directory.Exists(path) ? path : null;

    public static IReadOnlySet<string> ExpectedFailures() => ParseExpectedFailures(
        File.ReadLines(Path.Combine(AppContext.BaseDirectory, "expected-failures.txt")));

    public static IReadOnlySet<string> ParseExpectedFailures(IEnumerable<string> lines)
    {
        var entries = new HashSet<string>(StringComparer.Ordinal);
        foreach (string line in lines)
        {
            int comment = line.IndexOf('#', StringComparison.Ordinal);
            string entry = (comment < 0 ? line : line[..comment]).Trim();
            if (entry.Length != 0)
            {
                entries.Add(entry);
            }
        }

        return entries;
    }
}

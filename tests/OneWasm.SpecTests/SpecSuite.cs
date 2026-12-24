using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace RecursiveAI.OneWasm.SpecTests;

/// <summary>Results of one script.</summary>
/// <param name="File">As named in the expected failures: tag, then the path under test/core.</param>
/// <param name="Results">One per command.</param>
internal sealed record FileResult(string File, IReadOnlyList<(Command Command, Outcome Outcome, string Message)> Results)
{
    // Module and register commands count only when they fail.
    public int Passed => Results.Count(r => r.Outcome == Outcome.Passed && r.Command.IsAssertion);

    public int Failed => Results.Count(r => r.Outcome == Outcome.Failed);

    public int Skipped => Results.Count(r => r.Outcome == Outcome.Skipped);
}

/// <summary>
/// Lines of a script, as listed in a failures file: <c>tag/path</c> for every line, or
/// <c>tag/path:3,7-12</c>.
/// </summary>
internal sealed class LineSet
{
    private readonly List<(int First, int Last)> _ranges = [];

    public bool Contains(int line) => _ranges.Exists(r => line >= r.First && line <= r.Last);

    public static Dictionary<string, LineSet> Parse(IEnumerable<string> lines)
    {
        var files = new Dictionary<string, LineSet>(StringComparer.Ordinal);
        foreach (string line in lines)
        {
            int comment = line.IndexOf('#', StringComparison.Ordinal);
            string entry = (comment < 0 ? line : line[..comment]).Trim();
            if (entry.Length == 0)
            {
                continue;
            }

            int colon = entry.IndexOf(':', StringComparison.Ordinal);
            string file = colon < 0 ? entry : entry[..colon];
            if (!files.TryGetValue(file, out LineSet? set))
            {
                files[file] = set = new LineSet();
            }

            foreach (string range in colon < 0 ? ["1-2147483647"] : entry[(colon + 1)..].Split(','))
            {
                string[] ends = range.Split('-');
                set._ranges.Add((
                    int.Parse(ends[0], CultureInfo.InvariantCulture),
                    int.Parse(ends[^1], CultureInfo.InvariantCulture)));
            }
        }

        return files;
    }
}

/// <summary>Where the fetched suite is, how it is run, and which of its tests are known to fail.</summary>
internal static class SpecSuite
{
    /// <summary>The environment variable naming the folder tools/spec-suite/fetch.sh filled.</summary>
    public const string LocationVariable = "ONEWASM_SPEC_SUITE";

    /// <summary>Names the script a worker process is to run.</summary>
    public const string ScriptVariable = "ONEWASM_SPEC_SCRIPT";

    /// <summary>Set to 1 for scripts written in the syntax of release 1.0.</summary>
    public const string LegacyVariable = "ONEWASM_SPEC_LEGACY";

    /// <summary>The folder of the threads proposal's tests, listed like a release.</summary>
    public const string Threads = "threads";

    private static readonly TimeSpan FileTimeout = TimeSpan.FromSeconds(60);

    /// <summary>The suite folder, or null when it has not been fetched.</summary>
    public static string? Location =>
        Environment.GetEnvironmentVariable(LocationVariable) is { Length: > 0 } path && Directory.Exists(path) ? path : null;

    public static Dictionary<string, LineSet> ReadList(string name) =>
        LineSet.Parse(File.ReadLines(Path.Combine(AppContext.BaseDirectory, name)));

    public static IReadOnlyList<(string Name, string Path)> Scripts(string tag)
    {
        string root = Path.Combine(Location!, tag, "test", "core");
        // The older exception form is outside test/core; releases that have it list it under "legacy/".
        string legacy = Path.Combine(Location!, tag, "test", "legacy", "exceptions", "core");
        IEnumerable<(string, string)> older = Directory.Exists(legacy) ? Files(legacy, $"{tag}/legacy") : [];
        IEnumerable<(string, string)> scripts = Files(root, tag);
        if (tag == Threads)
        {
            // The proposal's repository also holds an old copy of the whole core suite, which the releases cover.
            // Of it, only the two files with shared memories are the proposal's own.
            scripts = scripts.Where(script => script.Item1.StartsWith($"{tag}/threads/", StringComparison.Ordinal)
                || script.Item1 == $"{tag}/memory.wast" || script.Item1 == $"{tag}/exports.wast");
        }

        return [.. scripts.Concat(older)
            .OrderBy(script => script.Item1, StringComparer.Ordinal)];
    }

    private static IEnumerable<(string, string)> Files(string root, string prefix) =>
        Directory.EnumerateFiles(root, "*.wast", SearchOption.AllDirectories)
            .Select(path => ($"{prefix}/{Path.GetRelativePath(root, path).Replace('\\', '/')}", path));

    public static async Task<IReadOnlyList<FileResult>> RunAsync(string tag, CancellationToken cancellationToken)
    {
        IReadOnlyList<(string Name, string Path)> scripts = Scripts(tag);
        var results = new FileResult[scripts.Count];
        var options = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 1, 8),
            CancellationToken = cancellationToken,
        };
        await Parallel.ForAsync(0, scripts.Count, options, async (i, token) =>
            results[i] = await RunFileAsync(scripts[i].Name, scripts[i].Path, tag == "wg-1.0", token));
        return results;
    }

    public static async Task<FileResult> RunFileAsync(
        string name, string path, bool legacy, CancellationToken cancellationToken)
    {
        List<Command> commands = Script.Parse(await File.ReadAllTextAsync(path, cancellationToken)).Commands;

        // This assembly again, as a worker; see StartupHook.
        string assembly = typeof(SpecSuite).Assembly.Location;
        var start = new ProcessStartInfo(Environment.ProcessPath!)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        if (Path.GetFileNameWithoutExtension(start.FileName) == "dotnet")
        {
            start.ArgumentList.Add(assembly);
        }

        start.Environment["DOTNET_STARTUP_HOOKS"] = assembly;
        start.Environment["DOTNET_GCHeapHardLimit"] = "0x80000000";
        start.Environment[ScriptVariable] = path;
        start.Environment[LegacyVariable] = legacy ? "1" : "0";

        using Process process = Process.Start(start)!;
        var reported = new (Outcome Outcome, string Message)?[commands.Count];
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(FileTimeout);
        bool timedOut = false;
        Task<string> errors = process.StandardError.ReadToEndAsync(CancellationToken.None);
        try
        {
            while (await process.StandardOutput.ReadLineAsync(timeout.Token) is { } line)
            {
                string[] parts = line.Split('\t', 3);
                if (parts.Length == 3 && int.TryParse(parts[0], CultureInfo.InvariantCulture, out int index)
                    && index >= 0 && index < commands.Count && int.TryParse(parts[1], CultureInfo.InvariantCulture, out int outcome))
                {
                    reported[index] = ((Outcome)outcome, parts[2]);
                }
            }

            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            cancellationToken.ThrowIfCancellationRequested();
            timedOut = true;
        }

        await process.WaitForExitAsync(cancellationToken);
        string error = await errors;
        string lost = timedOut
            ? "not reached: the script ran too long"
            : $"not reached: the worker exited with {process.ExitCode}: {error[..Math.Min(error.Length, 300)].ReplaceLineEndings(" ")}";
        return new FileResult(
            name,
            [.. commands.Select((command, i) => (command, reported[i]?.Outcome ?? Outcome.Failed, reported[i]?.Message ?? lost))]);
    }

    /// <summary>
    /// How the results differ from what is listed: a failure nobody listed, or a listed line that now passes.
    /// The lines of <paramref name="excused"/> may do either.
    /// </summary>
    public static IEnumerable<string> Differences(
        FileResult file, IReadOnlyDictionary<string, LineSet> expected, IReadOnlyDictionary<string, LineSet> excused)
    {
        foreach (var line in file.Results.Where(r => r.Outcome != Outcome.Skipped).GroupBy(r => r.Command.Line))
        {
            if (excused.TryGetValue(file.File, out LineSet? known) && known.Contains(line.Key))
            {
                continue;
            }

            bool listed = expected.TryGetValue(file.File, out LineSet? set) && set.Contains(line.Key);
            var failure = line.FirstOrDefault(r => r.Outcome == Outcome.Failed);
            if (failure.Command is not null && !listed)
            {
                yield return $"fails: {file.File}:{line.Key} {failure.Message}";
            }
            else if (failure.Command is null && listed)
            {
                yield return $"passes but is listed: {file.File}:{line.Key}";
            }
        }
    }

    /// <summary>The entry that lists a file's failures, or null when it has none to list.</summary>
    public static string? Entry(FileResult file, IReadOnlyDictionary<string, LineSet> permanent)
    {
        var ranges = new List<(int First, int Last)>();
        bool open = false;
        bool all = true;
        var lines = file.Results.Where(r => r.Outcome != Outcome.Skipped)
            .GroupBy(r => r.Command.Line, (line, results) => (line, failed: results.Any(r => r.Outcome == Outcome.Failed)));
        foreach ((int line, bool failed) in lines)
        {
            bool list = failed && !(permanent.TryGetValue(file.File, out LineSet? known) && known.Contains(line));
            all &= list;
            if (list && open)
            {
                ranges[^1] = (ranges[^1].First, line);
            }
            else if (list)
            {
                ranges.Add((line, line));
            }

            open = list;
        }

        return ranges.Count == 0 ? null
            : all ? file.File
            : $"{file.File}:{string.Join(',', ranges.Select(r => r.First == r.Last ? $"{r.First}" : $"{r.First}-{r.Last}"))}";
    }

    /// <summary>Counts per file and for the whole tag.</summary>
    public static string Report(string tag, IReadOnlyList<FileResult> files)
    {
        var report = new StringBuilder();
        report.AppendLine(CultureInfo.InvariantCulture, $"{"passed",8}{"failed",8}{"skipped",8}  file");
        foreach (FileResult file in files)
        {
            report.AppendLine(CultureInfo.InvariantCulture, $"{file.Passed,8}{file.Failed,8}{file.Skipped,8}  {file.File}");
        }

        report.AppendLine(Total(tag, files));
        return report.ToString();
    }

    public static string Total(string tag, IReadOnlyList<FileResult> files) => string.Create(
        CultureInfo.InvariantCulture,
        $"{tag}: {files.Sum(f => f.Passed)} passed, {files.Sum(f => f.Failed)} failed, {files.Sum(f => f.Skipped)} skipped in {files.Count} files");
}

using RecursiveAI.OneWasm.Text;

namespace RecursiveAI.OneWasm.SpecTests;

public class SpecSuiteTests
{
    private const string NotFetched = "The suite is not fetched; run tools/spec-suite/fetch.sh and set ONEWASM_SPEC_SUITE.";

    /// <summary>
    /// Runs every script of a release. What fails must be listed, and what is listed must fail; the new list is
    /// written beside the report.
    /// </summary>
    [Theory]
    [InlineData("wg-1.0")]
    [InlineData("wg-3.0")]
    [InlineData(SpecSuite.Threads)]
    public async Task Release(string tag)
    {
        Assert.SkipWhen(SpecSuite.Location is null, NotFetched);
        Dictionary<string, LineSet> expected = SpecSuite.ReadList("expected-failures.txt");
        Dictionary<string, LineSet> permanent = SpecSuite.ReadList("wg-1.0-differences.txt");

        IReadOnlyList<FileResult> files = await SpecSuite.RunAsync(tag, TestContext.Current.CancellationToken);

        string folder = AppContext.BaseDirectory;
        File.WriteAllText(Path.Combine(folder, $"spec-{tag}.txt"), SpecSuite.Report(tag, files));
        File.WriteAllLines(
            Path.Combine(folder, $"expected-failures-{tag}.actual.txt"),
            files.Select(f => SpecSuite.Entry(f, permanent)).OfType<string>());
        File.WriteAllLines(
            Path.Combine(folder, $"spec-{tag}-failures.log"),
            files.SelectMany(f => f.Results.Where(r => r.Outcome != Outcome.Passed)
                .Select(r => $"{f.File}:{r.Command.Line} {r.Command.Node.Head} {r.Outcome}: {r.Message}")));
        TestContext.Current.TestOutputHelper?.WriteLine(SpecSuite.Report(tag, files));
        if (Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY") is { Length: > 0 } summary)
        {
            File.AppendAllText(summary, SpecSuite.Total(tag, files) + "\n\n");
        }

        List<string> differences = [.. files.SelectMany(f => SpecSuite.Differences(f, expected, permanent))];
        differences.AddRange(expected.Keys.Concat(permanent.Keys)
            .Where(name => name.StartsWith($"{tag}/", StringComparison.Ordinal) && files.All(f => f.File != name))
            .Select(name => $"listed but not in the suite: {name}"));
        Assert.True(
            differences.Count == 0,
            $"{differences.Count} differences from the expected failures (new list in {folder}):\n"
            + string.Join('\n', differences.Take(40)));
    }

    /// <summary>Every module written as text in the scripts, outside assertions, turns into bytes.</summary>
    [Theory]
    [InlineData("wg-1.0")]
    [InlineData("wg-3.0")]
    [InlineData(SpecSuite.Threads)]
    public void TextModulesParse(string tag)
    {
        Assert.SkipWhen(SpecSuite.Location is null, NotFetched);
        var errors = new List<string>();
        int modules = 0;
        foreach ((string name, string path) in SpecSuite.Scripts(tag))
        {
            var script = Script.Parse(File.ReadAllText(path));
            foreach (Command command in script.Commands)
            {
                // Modules stand alone, or inside an assertion that expects them to get past the parser.
                Node node = command.Node;
                if (node.Head is "assert_invalid" or "assert_unlinkable" or "assert_trap")
                {
                    node = node[1];
                }

                if (node.Head != "module" || node.Items.Any(i => i.Atom is "binary" or "quote" or "instance"))
                {
                    continue;
                }

                int at = 1;
                at += at < node.Items.Count && node[at].Atom == "definition" ? 1 : 0;
                at += at < node.Items.Count && node[at].IsId ? 1 : 0;
                string fields = at < node.Items.Count ? script.Text[node[at].Start..(node.End - 1)] : "";
                modules++;
                try
                {
                    WasmText.ToBinary(fields, null, tag == "wg-1.0");
                }
                catch (WasmException e)
                {
                    errors.Add($"{name}:{command.Line} {e.Message}");
                }
            }
        }

        Assert.True(modules > 0);
        Assert.True(errors.Count == 0, $"{errors.Count} of {modules}:\n" + string.Join('\n', errors.Take(40)));
    }

    [Fact]
    public void ListsHoldFilesAndLineRanges()
    {
        Dictionary<string, LineSet> list = LineSet.Parse(["# note", "", "wg-1.0/i32.wast:12,20-22  # why", "wg-3.0/a.wast"]);

        Assert.True(list["wg-1.0/i32.wast"].Contains(12) && list["wg-1.0/i32.wast"].Contains(21));
        Assert.False(list["wg-1.0/i32.wast"].Contains(13));
        Assert.True(list["wg-3.0/a.wast"].Contains(1000));
    }
}

using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using RecursiveAI.OneWasm.Runtime.Compiled;

namespace RecursiveAI.OneWasm.Tests.Compiled;

/// <summary>
/// A function too large for the .NET compiler to optimise has a bound of its own on its frame. Hostile shapes of
/// that size are compiled in a process of their own, and their frames read from the .NET compiler's listing: each
/// must have been compiled unoptimised, as the bound assumes, into a frame no larger than it.
/// </summary>
public partial class HugeFrameTests
{
    [Fact]
    public void NoUnoptimisedFrameIsLargerThanItsBound()
    {
        Assert.SkipUnless(Emitter.KnowsUnoptimisedFrames, "No bound of its own for this runtime.");
        string listing = Path.GetTempFileName();
        try
        {
            var (output, errors) = StackCases.Apart(
                (FrameCases.Variable, FrameCases.Huge), ("DOTNET_JitDisasm", "wasm"), ("DOTNET_JitStdOutFile", listing));
            Assert.True(output is not null, $"The process died: {errors}");

            (int Bound, string Name, string Mode)[] cases = [.. output!.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.Trim().Split('\t'))
                .Select(parts => (int.Parse(parts[1], CultureInfo.InvariantCulture), parts[2], parts[3]))];
            (int Bound, string Name, string Mode)[] compiled = [.. cases.Where(c => c.Bound > 0)];
            List<(int Frame, bool Unoptimised)> methods = Methods(File.ReadLines(listing));
            Assert.Equal(compiled.Length, methods.Count);

            // Every shape is compiled at one of its sizes at least, and no other way than unoptimised.
            Assert.Empty(cases.GroupBy(c => Size().Replace(c.Name, "")).Where(g => g.All(c => c.Bound == 0)).Select(g => g.Key));
            var both = compiled.Zip(methods, (c, method) => (c.Name, c.Bound, c.Mode, method.Frame, method.Unoptimised)).ToArray();
            Assert.Empty(both.Where(c => c.Mode != "unoptimised" || !c.Unoptimised || c.Frame > c.Bound)
                .Select(c => $"{c.Name}: frame {c.Frame}, bound {c.Bound}, {c.Mode}, listed unoptimised {c.Unoptimised}"));
            if (Environment.GetEnvironmentVariable("ONEWASM_FRAME_REPORT") is { Length: > 0 } report)
            {
                File.WriteAllLines(report + ".huge", both.Select(c => string.Create(
                    CultureInfo.InvariantCulture, $"{(double)c.Frame / c.Bound:F2}\t{c.Frame}\t{c.Bound}\t{c.Name}")));
            }
        }
        finally
        {
            File.Delete(listing);
        }
    }

    [Theory]
    [InlineData("wasm", 0)]
    [InlineData("wasm", 500)]
    [InlineData("host", 0)]
    [InlineData("host", 500)]
    public void DeepRecursionThroughAHugeFunctionStaysWithinTheThreadsStack(string through, int vectors)
    {
        foreach (int kilobytes in (int[])[256, 1024, 8192])
        {
            var (output, errors) = StackCases.Apart(
                (FrameCases.Variable, $"{FrameCases.Recursion} {through} {vectors} Eager {kilobytes}"));
            Assert.True(output is not null, $"{kilobytes} KB: the process died: {errors}");

            // The result of the whole recursion, or the limit on its depth, which may be met first.
            string result = through == "host" ? "107" : "20007";
            string compiled = Emitter.KnowsUnoptimisedFrames ? "unoptimised" : "interpreted";
            Assert.True(
                output == $"{result} {compiled}" || output == "limit CallDepth", $"{kilobytes} KB: {output}");
        }
    }

    // Each method of the listing: what its prologue takes from the stack, and whether it was left unoptimised.
    private static List<(int Frame, bool Unoptimised)> Methods(IEnumerable<string> listing)
    {
        bool arm = RuntimeInformation.ProcessArchitecture == Architecture.Arm64;
        var methods = new List<(int Frame, bool Unoptimised)>();
        var prologue = new List<string>();
        bool inPrologue = false;
        foreach (string line in listing)
        {
            if (line.StartsWith("; Assembly listing for method", StringComparison.Ordinal))
            {
                methods.Add((0, false));
                prologue.Clear();
                inPrologue = true;
            }
            else if (inPrologue && line.Contains("_IG02", StringComparison.Ordinal))
            {
                methods[^1] = (arm ? FrameListings.Arm64(prologue) : FrameListings.X64(prologue), methods[^1].Unoptimised);
                inPrologue = false;
            }
            else if (inPrologue)
            {
                if (line.Contains("MinOpts code", StringComparison.Ordinal))
                {
                    methods[^1] = (0, true);
                }

                prologue.Add(line);
            }
        }

        return methods;
    }

    [GeneratedRegex(@" x\d+")]
    private static partial Regex Size();
}

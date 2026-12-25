using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace RecursiveAI.OneWasm.Tests.Compiled;

/// <summary>
/// No frame of a compiled method may be larger than either of the compiler's figures for it: the store lets small
/// functions go without a look at the thread's stack by the simple one, and the other decides which functions are
/// compiled. The frames are read from the .NET compiler's own listing, in a process of its own.
/// </summary>
public partial class FrameTests
{
    [Fact]
    public void NoFrameIsLargerThanItsFigures()
    {
        Assert.SkipUnless(RuntimeInformation.ProcessArchitecture == Architecture.X64, "Reads x64 listings.");
        string listing = Path.GetTempFileName();
        try
        {
            var (output, errors) = StackCases.Apart(
                (FrameCases.Variable, "1"), ("DOTNET_JitDisasm", "wasm"), ("DOTNET_JitStdOutFile", listing));
            Assert.True(output is not null, $"The process died: {errors}");

            (int Figure, int Bound, string Name)[] cases = [.. output!.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.Trim().Split('\t'))
                .Select(parts => (int.Parse(parts[0], CultureInfo.InvariantCulture), int.Parse(parts[1], CultureInfo.InvariantCulture), parts[2]))];
            (int Figure, int Bound, string Name)[] compiled = [.. cases.Where(c => c.Bound > 0)];
            List<int> frames = Frames(File.ReadLines(listing));
            Assert.Equal(compiled.Length, frames.Count);

            // Every shape is compiled at one of its sizes at least.
            Assert.Empty(cases.Where(c => !c.Name.StartsWith("mix", StringComparison.Ordinal))
                .GroupBy(c => Size().Replace(c.Name, "")).Where(g => g.All(c => c.Bound == 0)).Select(g => g.Key));
            var both = compiled.Zip(frames, (c, frame) => (c.Name, c.Figure, c.Bound, Frame: frame)).ToArray();
            Assert.Empty(both.Where(c => c.Frame > c.Bound || c.Frame > c.Figure)
                .Select(c => $"{c.Name}: frame {c.Frame}, figure {c.Figure}, bound {c.Bound}"));
            if (Environment.GetEnvironmentVariable("ONEWASM_FRAME_REPORT") is { Length: > 0 } report)
            {
                File.WriteAllLines(report, both.Select(c => string.Create(CultureInfo.InvariantCulture,
                    $"{(double)c.Frame / c.Bound:F2}\t{(double)c.Frame / c.Figure:F2}\t{c.Frame}\t{c.Figure}\t{c.Bound}\t{c.Name}")));
            }
        }
        finally
        {
            File.Delete(listing);
        }
    }

    // What each method's prologue takes from the stack: the registers it pushes and what it makes room for.
    private static List<int> Frames(IEnumerable<string> listing)
    {
        var frames = new List<int>();
        bool prologue = false;
        int probed = 0;
        foreach (string line in listing)
        {
            if (line.StartsWith("; Assembly listing for method", StringComparison.Ordinal))
            {
                frames.Add(8);
                prologue = true;
                probed = 0;
            }
            else if (prologue && line.Contains("_IG02", StringComparison.Ordinal))
            {
                prologue = false;
            }
            else if (prologue)
            {
                if (Push().IsMatch(line))
                {
                    frames[^1] += 8;
                }
                else if (Probe().Match(line) is { Success: true } probe)
                {
                    // Large frames are probed page by page first, with the new stack pointer in a register.
                    probed = Number(probe.Groups[1].Value);
                    frames[^1] += probed;
                }
                else if (probed == 0 && Room().Match(line) is { Success: true } room)
                {
                    frames[^1] += Number(room.Groups[1].Value);
                }
            }
        }

        return frames;
    }

    private static int Number(string text) =>
        text.StartsWith("0x", StringComparison.Ordinal) ? Convert.ToInt32(text[2..], 16)
        : text.EndsWith('H') ? Convert.ToInt32(text[..^1], 16)
        : int.Parse(text, CultureInfo.InvariantCulture);

    [GeneratedRegex(@" x\d+")]
    private static partial Regex Size();

    [GeneratedRegex(@"\bpush +r")]
    private static partial Regex Push();

    // On Windows the size goes to the probe in eax.
    [GeneratedRegex(@"(?:lea +\w+, \[rsp-|mov +eax, )(0x[0-9A-F]+|[0-9A-F]+H|\d+)")]
    private static partial Regex Probe();

    [GeneratedRegex(@"sub +rsp, (0x[0-9A-F]+|[0-9A-F]+H|\d+)")]
    private static partial Regex Room();
}

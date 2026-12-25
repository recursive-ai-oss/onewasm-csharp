using System.Globalization;
using System.Text.RegularExpressions;

namespace RecursiveAI.OneWasm.Tests.Compiled;

/// <summary>What a prologue in the .NET compiler's listing takes from the stack.</summary>
internal static partial class FrameListings
{
    // The return address, the registers pushed and the room made. Large frames are probed page by page first, with
    // the new stack pointer in a register (on Windows the size goes to the probe in eax).
    public static int X64(IEnumerable<string> prologue)
    {
        int frame = 8;
        int probed = 0;
        foreach (string line in prologue)
        {
            if (Push().IsMatch(line))
            {
                frame += 8;
            }
            else if (Probe().Match(line) is { Success: true } probe)
            {
                probed = Number(probe.Groups[1].Value);
                frame += probed;
            }
            else if (probed == 0 && Room().Match(line) is { Success: true } room)
            {
                frame += Number(room.Groups[1].Value);
            }
        }

        return frame;
    }

    // Registers are saved by stores that move the stack pointer first; the rest is subtracted from it, by a constant
    // or by a register set just before.
    public static int Arm64(IEnumerable<string> prologue)
    {
        int frame = 0;
        var registers = new Dictionary<string, int>();
        foreach (string line in prologue)
        {
            if (Saved().Match(line) is { Success: true } saved)
            {
                frame += Number(saved.Groups[1].Value);
            }
            else if (Lowered().Match(line) is { Success: true } lowered)
            {
                frame += Number(lowered.Groups[1].Value) << (lowered.Groups[2].Success ? 12 : 0);
            }
            else if (Set().Match(line) is { Success: true } set)
            {
                registers[set.Groups[1].Value] = Number(set.Groups[2].Value);
            }
            else if (LoweredBy().Match(line) is { Success: true } by)
            {
                // An unknown size fails the test rather than pass it.
                frame += registers.TryGetValue(by.Groups[1].Value, out int size) ? size : int.MaxValue / 2;
            }
        }

        return frame;
    }

    private static int Number(string text) =>
        text.StartsWith("0x", StringComparison.Ordinal) ? Convert.ToInt32(text[2..], 16)
        : text.EndsWith('H') ? Convert.ToInt32(text[..^1], 16)
        : int.Parse(text, CultureInfo.InvariantCulture);

    [GeneratedRegex(@"\bpush +r")]
    private static partial Regex Push();

    [GeneratedRegex(@"(?:lea +\w+, \[rsp-|mov +eax, )(0x[0-9A-F]+|[0-9A-F]+H|\d+)")]
    private static partial Regex Probe();

    [GeneratedRegex(@"sub +rsp, (0x[0-9A-F]+|[0-9A-F]+H|\d+)")]
    private static partial Regex Room();

    [GeneratedRegex(@"\bst[rp] .*\[sp, *#-(0x[0-9A-F]+|\d+)\]!")]
    private static partial Regex Saved();

    [GeneratedRegex(@"\bsub +sp, sp, #(0x[0-9A-F]+|\d+)(, LSL #12)?")]
    private static partial Regex Lowered();

    [GeneratedRegex(@"\bmov(?:z)? +([wx]\d+), #(0x[0-9A-F]+|\d+)")]
    private static partial Regex Set();

    [GeneratedRegex(@"\bsub +sp, sp, ([wx]\d+)")]
    private static partial Regex LoweredBy();
}

using System.Runtime.InteropServices;

namespace RecursiveAI.OneWasm.Tests.Compiled;

/// <summary>
/// No module may overflow the host stack through compiled code. ONEWASM_STACK_GRID=1 runs every shape on every
/// thread size, in both modes that compile, directly and through a host function.
/// </summary>
public class StackTests
{
    // Each shape at about the largest that is still compiled, and larger, which is not.
    private static readonly (string Shape, int Largest, int Larger)[] Shapes =
    [
        ("returns", 1, 24), ("brtable-returns", 0, 24), ("brtable-moves", 15, 30), ("calls", 900, 3000),
        ("floats", 350, 1500), ("indirect", 130, 800), ("params", 8, 20), ("results", 3, 10), ("locals", 4, 16),
        ("stack", 20, 40), ("globals", 400, 2000), ("loads", 800, 2000), ("sites", 400, 1500), ("loops", 500, 1500), ("switches", 2000, 3900),
        ("vector-locals", 32, 70), ("vector-stack", 42, 90), ("vector-loops", 900, 2000), ("vector-moves", 35, 80),
        ("vector-params", 8, 20), ("vector-ops", 145, 300),
        ("try-calls", 320, 800), ("try-handlers", 192, 500), ("try-rethrows", 288, 1200), ("try-slow", 320, 800),
        ("try-vectors", 200, 500),
    ];

    public static TheoryData<string> Cases()
    {
        var cases = new TheoryData<string>();
        if (Environment.GetEnvironmentVariable("ONEWASM_STACK_GRID") == "1")
        {
            foreach (string shape in (ReadOnlySpan<string>)["reenter", "alternate", "tiers"])
            {
                foreach (int kilobytes in (ReadOnlySpan<int>)[192, 256, 384, 512, 1024])
                {
                    foreach (int count in (ReadOnlySpan<int>)[1, 500, 2000])
                    {
                        cases.Add($"{shape} {count} Auto {kilobytes} direct return");
                        cases.Add($"{shape} {count} Eager {kilobytes} direct return");
                    }
                }
            }

            foreach (int count in (ReadOnlySpan<int>)[1, 15, 255, 1023, 4095])
            {
                foreach (int kilobytes in (ReadOnlySpan<int>)[192, 256, 384, 512, 1024])
                {
                    cases.Add($"huge {count} Auto {kilobytes} direct return");
                    cases.Add($"huge {count} Eager {kilobytes} direct return");
                }
            }

            foreach ((string shape, int count) in Shapes.SelectMany(s => new[] { (s.Shape, s.Largest), (s.Shape, s.Larger) }))
            {
                foreach (int kilobytes in (ReadOnlySpan<int>)[256, 384, 512, 1024, 1536, 8192])
                {
                    foreach (string mode in (ReadOnlySpan<string>)["Auto", "Eager"])
                    {
                        cases.Add($"{shape} {count} {mode} {kilobytes} direct return");
                        cases.Add($"{shape} {count} {mode} {kilobytes} host return");
                    }

                    cases.Add($"{shape} {count} Eager {kilobytes} direct trap");
                    if (!shape.EndsWith("returns", StringComparison.Ordinal))
                    {
                        cases.Add($"{shape} {count} Auto {kilobytes} direct throw");
                        cases.Add($"{shape} {count} Eager {kilobytes} direct throw");
                    }
                }
            }

            return cases;
        }

        // Host re-entry at growing depth, several threads and alternation between tiers; see StackCases.Returns.
        cases.Add("reenter 500 Eager 256 direct return");
        cases.Add("reenter 2000 Auto 384 direct return");
        cases.Add("alternate 500 Eager 256 direct return");
        cases.Add("alternate 2000 Auto 384 direct return");

        // A change of tier at every level, far more of them than are made without a look each.
        cases.Add("tiers 1 Eager 256 direct return");
        cases.Add("tiers 500 Auto 256 direct return");
        cases.Add("tiers 2000 Eager 384 direct return");

        // Small frames between functions too large to be optimised.
        cases.Add("huge 15 Eager 256 direct return");
        cases.Add("huge 1023 Eager 384 direct return");
        cases.Add("huge 255 Auto 512 direct return");

        // The shape that once ended the process, then each on a small thread or a common one.
        cases.Add("returns 24 Auto 256 direct return");

        // A large frame reached by calls that once went without a look, from many depths.
        cases.Add("window 2000 Eager 384 direct return");
        cases.Add("window 3750 Eager 384 direct return");
        cases.Add("switches 2000 Eager 384 direct return");
        cases.Add("returns 1 Eager 1536 direct return");
        cases.Add("brtable-returns 0 Eager 256 direct return");
        cases.Add("brtable-moves 15 Eager 256 direct return");
        cases.Add("calls 900 Eager 384 direct return");
        cases.Add("floats 350 Eager 256 direct trap");
        cases.Add("indirect 130 Auto 512 direct return");
        cases.Add("params 8 Eager 256 direct return");
        cases.Add("results 3 Eager 384 host return");
        cases.Add("locals 4 Eager 256 direct return");
        cases.Add("stack 20 Eager 1536 host return");
        cases.Add("globals 400 Eager 256 direct return");
        cases.Add("loads 800 Auto 1024 host return");
        cases.Add("sites 400 Auto 1024 direct return");
        cases.Add("sites 400 Eager 256 direct return");
        cases.Add("loops 60 Eager 1536 direct return");
        cases.Add("loops 500 Auto 256 direct return");
        cases.Add("vector-locals 32 Eager 256 direct return");
        cases.Add("vector-stack 42 Auto 512 host return");
        cases.Add("vector-loops 900 Eager 1536 direct return");
        cases.Add("vector-moves 35 Eager 256 direct trap");
        cases.Add("vector-params 8 Eager 256 direct return");
        cases.Add("vector-ops 145 Auto 256 direct return");
        cases.Add("try-calls 320 Eager 256 direct throw");
        cases.Add("try-handlers 192 Auto 384 direct throw");
        cases.Add("try-rethrows 288 Eager 1536 direct throw");
        cases.Add("try-slow 320 Eager 512 direct throw");
        cases.Add("try-slow 320 Auto 256 host return");
        cases.Add("try-vectors 200 Eager 256 direct return");
        cases.Add("calls 900 Eager 256 direct throw");

        return cases;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void DeepRecursionThroughLargeFramesEndsCleanly(string specification)
    {
        (string? outcome, string errors) = StackCases.RunApart(specification);
        Assert.True(outcome is not null, $"The process died: {errors}");

        // Running out of stack is the call depth limit, whichever tier meets it. Given room, the result is right.
        if (outcome != "limit CallDepth")
        {
            Assert.StartsWith(specification.EndsWith("trap", StringComparison.Ordinal) ? "trap Unreachable" : "7 ", outcome, StringComparison.Ordinal);
        }
        else
        {
            Assert.DoesNotContain(" 8192 ", specification, StringComparison.Ordinal);
        }
    }

    // Where this fails, the .NET compiler no longer gives the look its frame without clearing it: execution stays
    // safe, clearing the room instead, and is much slower.
    [Fact]
    public void TheLookForSpareStackNeedNotClearIt() => Assert.True(WasmStore.SpareFrameIsThere());

    // Without vector instructions, frames of vector code are several times their figures, so none is compiled.
    [Fact]
    public void VectorCodeStaysInterpretedWhereVectorsAreSoftware()
    {
        Assert.SkipUnless(RuntimeInformation.ProcessArchitecture == Architecture.X64, "Turns off x64 instructions.");
        foreach ((string shape, string expected) in ((string, string)[])[("vector-ops", "7 interpreted"), ("sites", "7 compiled")])
        {
            (string? outcome, string errors) = StackCases.Apart(
                (StackCases.Variable, $"{shape} 1 Eager 8192 direct return"), ("DOTNET_EnableHWIntrinsic", "0"));
            Assert.True(outcome?.Trim() == expected, $"{shape}: {outcome ?? errors}");
        }
    }

    // The cases above mean something only while the shapes are compiled.
    [Fact]
    public void TheLargestShapesAreStillCompiled()
    {
        foreach ((string shape, int count, _) in Shapes)
        {
            (string? outcome, string errors) = StackCases.RunApart($"{shape} {count} Eager 8192 direct return");
            Assert.True(outcome == "7 compiled", $"{shape} {count}: {outcome ?? errors}");
        }
    }
}

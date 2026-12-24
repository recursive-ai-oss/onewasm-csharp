namespace RecursiveAI.OneWasm.SpecTests;

public class SpecSuiteTests
{
    [Fact]
    public void ExpectedFailuresSkipCommentsAndBlankLines() =>
        Assert.Equal(["wg-1.0/i32.wast:12"], SpecSuite.ParseExpectedFailures(["# note", "", "wg-1.0/i32.wast:12  # why"]));
}

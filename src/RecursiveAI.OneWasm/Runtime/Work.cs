namespace RecursiveAI.OneWasm.Runtime;

/// <summary>
/// What work costs, for every way of running code. A call and a loop turn are one unit each. What a single
/// instruction does in proportion to a number is charged by size on top: a unit for every 64 bytes it
/// allocates, clears or copies (a table element or a value slot counts as 8), rounded down.
/// </summary>
internal static class Work
{
    private const int BytesPerUnit = 64;

    // The most a bulk operation does between two looks at the budget.
    private const int StepBytes = 64 << 10;

    public static long ForBytes(long bytes) => bytes / BytesPerUnit;

    public static long ForElements(long elements) => elements / (BytesPerUnit / 8);

    public static long ForSlots(long slots) => slots / (BytesPerUnit / 8);

    /// <summary>The cost of a run of memory bytes or of table elements.</summary>
    public static long For<T>(int length) => typeof(T) == typeof(byte) ? ForBytes(length) : ForElements(length);

    /// <summary>How many of them make one step of a long operation.</summary>
    public static int Step<T>() => typeof(T) == typeof(byte) ? StepBytes : StepBytes / 8;
}

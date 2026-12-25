namespace RecursiveAI.OneWasm.Runtime;

/// <summary>
/// What work costs, for every way of running code. A call and a loop turn are one unit each, and so is every
/// further stretch of some hundred instructions (see <see cref="ChargePoints{TSink}"/>). What a single
/// instruction does in proportion to a number is charged by size on top: a unit for every 64 bytes it
/// allocates, clears or copies (a table element or a value slot counts as 8), rounded down. The search for an
/// exception's handler is a unit for each frame, <c>try</c> and clause it looks at; a <c>throw</c> also costs by
/// the values it moves, a unit for every 64 bytes of them, and the values a handler takes count as slots do. A thread that stays
/// blocked in a wait pays a unit for every microsecond, counted in slices of 20 ms, so that a budget also ends a
/// wait that nothing else would; one notified within its first slice pays nothing for the time.
/// </summary>
internal static class Work
{
    /// <summary>The length of code, in instructions with slow ones counted more, that costs a unit by itself.</summary>
    public const int Stretch = 128;

    /// <summary>
    /// Evaluating a constant expression, of which a module can declare a million: it makes objects of its own and
    /// takes about as long as this many calls.
    /// </summary>
    public const int ConstantExpression = 8;

    private const int BytesPerUnit = 64;

    // The most a bulk operation does between two looks at the budget.
    private const int StepBytes = 64 << 10;

    /// <summary>The most a search for a handler looks at between two looks at the budget.</summary>
    public const int SearchSteps = 1024;

    /// <summary>What a millisecond blocked in a wait costs.</summary>
    public const int PerBlockedMillisecond = 1000;

    public static long ForBytes(long bytes) => bytes / BytesPerUnit;

    public static long ForElements(long elements) => elements / (BytesPerUnit / 8);

    public static long ForSlots(long slots) => slots / (BytesPerUnit / 8);

    /// <summary>The cost of a run of memory bytes or of table elements.</summary>
    public static long For<T>(int length) => typeof(T) == typeof(byte) ? ForBytes(length) : ForElements(length);

    /// <summary>How many of them make one step of a long operation.</summary>
    public static int Step<T>() => typeof(T) == typeof(byte) ? StepBytes : StepBytes / 8;
}

namespace RecursiveAI.OneWasm.Runtime.Compiled;

/// <summary>
/// A compiled function, entered at its start or at one loop header. It runs the frame at <paramref name="fp"/>
/// (see <see cref="FrameLayout"/>) until the function returns, leaving the results in the frame's first slots.
/// It refers to the module only by index, so every store and instance of the module shares it.
/// </summary>
internal delegate void CompiledMethod(WasmStore store, WasmInstance instance, int fp);

/// <summary>A compiled method and what it costs.</summary>
/// <param name="Method">The code.</param>
/// <param name="Direct">
/// For a function's start, the method compiled code calls: it takes the store, the instance, the frame's position
/// and the parameters as they are, returns the one result if there is one, and does what entering and leaving a
/// function does. Null for a loop's header, and for a function with too many parameters.
/// </param>
/// <param name="Bytes">What a store is charged for using it: an estimate of the machine code and metadata.</param>
/// <param name="StackBytes">
/// What one activation counts for against the store's budgets of host stack. Above <see cref="SmallFrame"/>, the
/// function looks at the thread's stack on every call.
/// </param>
/// <param name="SimpleFigure">See <see cref="Emitter.SimpleFigure"/>.</param>
/// <param name="FrameBound">See <see cref="Emitter.FrameBound"/>.</param>
internal sealed record CompiledBody(
    CompiledMethod Method, Delegate? Direct, int Bytes, int StackBytes, long SimpleFigure, long FrameBound)
{
    /// <summary>Emitted for the .NET compiler's unoptimised mode, with the bound on its frame that goes with it.</summary>
    public bool Unoptimised { get; init; }

    /// <summary>
    /// The largest <see cref="Emitter.SimpleFigure"/> of a function that may be called without a look at the
    /// thread's stack.
    /// </summary>
    public const int SmallFrame = 4 * 1024;

    private const int MaxIlBytes = 256 * 1024;

    /// <summary>
    /// The most IL a function may become: in proportion to its own size, so that what compiling takes is known
    /// before it starts. Real code stays well inside; calls and branches that carry hundreds of values do not.
    /// </summary>
    public static int MaxIl(int bodyLength, int frameSlots) =>
        (int)Math.Min(MaxIlBytes, 4096 + (32L * bodyLength) + (16L * frameSlots));

    /// <summary>
    /// The same for unoptimised code, in which every value made is stored and loaded again, which adds to the IL.
    /// </summary>
    public static int MaxUnoptimisedIl(int maxIl) => 2 * maxIl;

    /// <summary>An estimate of the machine code and metadata of this much IL.</summary>
    public static int Cost(int ilBytes) => 512 + (ilBytes * 6);
}

/// <summary>
/// One way into a function's compiled code, its start or one loop header, shared by every store that runs its
/// module.
/// </summary>
internal sealed class CompiledUnit
{
    public volatile CompiledBody? Body;
    public volatile bool Requested;

    /// <summary>The compiler left the function interpreted.</summary>
    public volatile bool Failed;

    /// <summary>For a loop, the times it has been seen running.</summary>
    public int Looks;
}

/// <summary>
/// The compiled state of one translated function, shared by every store that runs its module. The counters are
/// updated without locks where a lost update only moves the moment of compiling.
/// </summary>
internal sealed class Tiering
{
    public int Calls;

    /// <summary>How many loops have had code asked for.</summary>
    public int LoopEntries;

    public CompiledUnit Entry { get; } = new();

    /// <summary>One place per loop of the function, made when the first loop gets hot.</summary>
    public CompiledUnit?[]? Loops;
}

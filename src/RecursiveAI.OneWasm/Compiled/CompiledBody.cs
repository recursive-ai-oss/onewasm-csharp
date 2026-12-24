namespace RecursiveAI.OneWasm.Runtime.Compiled;

/// <summary>
/// A compiled function, entered at its start or at one loop header. It runs the frame at <paramref name="fp"/>
/// (see <see cref="FrameLayout"/>) until the function returns, leaving the results in the frame's first slots.
/// It refers to the module only by index, so every store and instance of the module shares it.
/// </summary>
internal delegate void CompiledMethod(WasmStore store, WasmInstance instance, int fp);

/// <summary>A compiled method and what it costs.</summary>
/// <param name="Method">The code.</param>
/// <param name="Bytes">What a store is charged for using it: an estimate of the machine code and metadata.</param>
/// <param name="StackBytes">An estimate of the host stack one activation takes, with the call that made it.</param>
internal sealed record CompiledBody(CompiledMethod Method, int Bytes, int StackBytes);

/// <summary>
/// The compiled state of one translated function, shared by every store that runs its module. The counters are
/// updated without locks: a lost update only moves the moment of compiling.
/// </summary>
internal sealed class Tiering
{
    public int Calls;
    public int LoopTurnsSeen;
    public bool Requested;
    public volatile CompiledBody? Body;

    /// <summary>One entry per loop of the function, made when the first loop gets hot.</summary>
    public CompiledBody?[]? Loops;

    public bool[]? LoopsRequested;
}

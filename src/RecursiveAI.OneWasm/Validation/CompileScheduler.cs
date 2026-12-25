namespace RecursiveAI.OneWasm.Validation;

/// <summary>Who asks for background compiles: one script engine, or all C# callers together.</summary>
internal sealed class CompileOwner
{
    public static readonly CompileOwner Host = new();

    // One entry for each worker a compile wants. Read and changed under the scheduler's lock only.
    internal readonly LinkedList<WasmStreamingCompiler> Turns = new();
}

/// <summary>
/// Runs every background compile of the process on at most <see cref="Limit"/> thread pool threads at once. A
/// compile works in turns of a few milliseconds and holds no thread between them. Owners take turns in rotation,
/// so that one with many large modules waiting delays another's compile by little; an owner's own compiles
/// run in the order they were started.
/// </summary>
internal static class CompileScheduler
{
    // As many as one large module can use, so that a module alone is compiled as fast as the machine lets it,
    // and no number of modules takes more.
    public static readonly int Limit = ModuleValidator.Threads(long.MaxValue);

    // How long a pool thread is kept before it goes to the back of the pool's queue, behind the host's own work.
    private const long SliceMilliseconds = 50;

    private static readonly Lock Gate = new();

    // The owners that have turns waiting.
    private static readonly Queue<CompileOwner> Ready = new();
    private static int _workers;

    /// <summary>The threads working or about to.</summary>
    internal static int Workers => Volatile.Read(ref _workers);

    /// <summary>The turns waiting for a thread.</summary>
    internal static int Waiting(CompileOwner owner)
    {
        lock (Gate)
        {
            return owner.Turns.Count;
        }
    }

    /// <param name="owner">Whose compile it is.</param>
    /// <param name="compiler">The compile that has work.</param>
    /// <param name="again">
    /// It has just had a turn, and goes on before the owner's later compiles, so that few are half done at a time.
    /// </param>
    public static void Add(CompileOwner owner, WasmStreamingCompiler compiler, bool again = false)
    {
        lock (Gate)
        {
            if (owner.Turns.Count == 0)
            {
                Ready.Enqueue(owner);
            }

            if (again)
            {
                owner.Turns.AddFirst(compiler);
            }
            else
            {
                owner.Turns.AddLast(compiler);
            }

            if (_workers < Limit)
            {
                _workers++;
                Queue();
            }
        }
    }

    private static void Queue() => ThreadPool.UnsafeQueueUserWorkItem(static _ => Work(), null);

    private static void Work()
    {
        long until = Environment.TickCount64 + SliceMilliseconds;
        do
        {
            CompileOwner? owner;
            WasmStreamingCompiler compiler;
            lock (Gate)
            {
                if (!Ready.TryDequeue(out owner))
                {
                    _workers--;
                    return;
                }

                compiler = owner.Turns.First!.Value;
                owner.Turns.RemoveFirst();
                if (owner.Turns.Count > 0)
                {
                    Ready.Enqueue(owner);
                }
            }

            if (compiler.Turn())
            {
                Add(owner, compiler, again: true);
            }
        }
        while (Environment.TickCount64 < until);

        Queue();
    }
}

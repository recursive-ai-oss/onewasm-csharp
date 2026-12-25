namespace RecursiveAI.OneWasm.Validation;

/// <summary>Who asks for background compiles: one script engine, or all C# callers together.</summary>
internal sealed class CompileOwner
{
    public static readonly CompileOwner Host = new();

    // One entry for each worker a compile wants, and the turns being taken. Read and changed under the
    // scheduler's lock only.
    internal readonly PriorityQueue<WasmStreamingCompiler, long> Turns = new();

    // How many turns may wait before those of closed compiles are swept out.
    internal int SweepAt = FirstSweep;
    internal const int FirstSweep = 64;

    // The compiles it has asked for, which numbers them.
    internal long Made;
    internal int Running;
}

/// <summary>
/// Runs every background compile of the process in turns of a few milliseconds, holding no thread between them.
/// Owners take turns in rotation, so that one with many large modules waiting delays another's compile by little.
/// An owner's own threads go to the compile that comes first by <see cref="WasmStreamingCompiler.Priority"/>, so
/// that its compiles finish one after another and not all at the end. At most <see cref="Limit"/> turns run at once,
/// and one more for an owner that has none running: not every step of a compile can pause, so however long one
/// owner's steps take, a thread is left for the next.
/// </summary>
internal static class CompileScheduler
{
    // As many as one large module can use, so that a module alone is compiled as fast as the machine lets it,
    // and no number of modules of one owner takes more.
    public static readonly int Limit = ModuleValidator.Threads(long.MaxValue);

    // How long a pool thread is kept before it goes to the back of the pool's queue, behind the host's own work.
    private const long SliceMilliseconds = 50;

    private static readonly Lock Gate = new();

    // The owners that have turns waiting, the next to have one first.
    private static readonly LinkedList<CompileOwner> Ready = new();
    private static int _workers;
    private static int _running;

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

    /// <summary>The turns of an owner being taken.</summary>
    internal static int Running(CompileOwner owner)
    {
        lock (Gate)
        {
            return owner.Running;
        }
    }

    public static void Add(CompileOwner owner, WasmStreamingCompiler compiler)
    {
        lock (Gate)
        {
            Put(owner, compiler);
            if (MayRun(owner))
            {
                Hire();
            }
        }
    }

    private static void Put(CompileOwner owner, WasmStreamingCompiler compiler)
    {
        if (owner.Turns.Count == 0)
        {
            Ready.AddLast(owner);
        }
        else if (owner.Turns.Count >= owner.SweepAt)
        {
            Sweep(owner);
        }

        owner.Turns.Enqueue(compiler, compiler.Priority);
    }

    // A compile given up while it waits leaves its turns behind, and behind older compiles they would pile up for as
    // long as those take. Looking again only once the queue has doubled costs each Put a constant on average.
    private static void Sweep(CompileOwner owner)
    {
        var live = new List<(WasmStreamingCompiler, long)>();
        foreach ((WasmStreamingCompiler compiler, long priority) in owner.Turns.UnorderedItems)
        {
            if (!compiler.Closed)
            {
                live.Add((compiler, priority));
            }
        }

        if (live.Count < owner.Turns.Count)
        {
            owner.Turns.Clear();
            owner.Turns.EnqueueRange(live);
        }

        owner.SweepAt = Math.Max(CompileOwner.FirstSweep, 2 * live.Count);
    }

    private static bool MayRun(CompileOwner owner) => owner.Running == 0 || _running < Limit;

    // One more thread, unless there are as many as can ever be busy.
    private static void Hire()
    {
        if (_workers <= Limit)
        {
            _workers++;
            Queue();
        }
    }

    private static void Queue() => ThreadPool.UnsafeQueueUserWorkItem(static _ => Work(), null);

    private static void Work()
    {
        long until = Environment.TickCount64 + SliceMilliseconds;
        CompileOwner? owner = null;
        WasmStreamingCompiler? compiler = null;
        bool again = false;
        while (true)
        {
            lock (Gate)
            {
                if (owner is not null)
                {
                    owner.Running--;
                    _running--;

                    if (again)
                    {
                        Put(owner, compiler!);
                    }

                    if (Environment.TickCount64 >= until)
                    {
                        break;
                    }
                }

                // Whatever makes a turn possible happens under this lock, and is followed by another look.
                LinkedListNode<CompileOwner>? next = Next();
                if (next is null)
                {
                    _workers--;
                    return;
                }

                owner = next.Value;
                compiler = owner.Turns.Dequeue();
                Ready.Remove(next);
                if (owner.Turns.Count > 0)
                {
                    Ready.AddLast(next);
                }

                owner.Running++;
                _running++;
                if (Next() is not null)
                {
                    Hire();
                }
            }

            again = compiler.Turn();
        }

        Queue();
    }

    // Only owners with a turn running are ever passed over, and those are few.
    private static LinkedListNode<CompileOwner>? Next()
    {
        LinkedListNode<CompileOwner>? node = Ready.First;
        while (node is not null && !MayRun(node.Value))
        {
            node = node.Next;
        }

        return node;
    }
}

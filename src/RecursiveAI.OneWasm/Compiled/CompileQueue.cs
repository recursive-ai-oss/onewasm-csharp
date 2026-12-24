using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;

namespace RecursiveAI.OneWasm.Runtime.Compiled;

/// <summary>Background compiling: a queue drained by at most two thread-pool workers, however many stores ask.</summary>
internal static class CompileQueue
{
    private const int MaxWorkers = 2;

    private static readonly ConcurrentQueue<Action> Pending = new();
    private static int _workers;

    public static void Add(Action work)
    {
        Pending.Enqueue(work);
        Start();
    }

    private static void Start()
    {
        if (Interlocked.Increment(ref _workers) > MaxWorkers)
        {
            Interlocked.Decrement(ref _workers);
            return;
        }

        ThreadPool.QueueUserWorkItem(static _ => Drain());
    }

    private static void Drain()
    {
        while (Pending.TryDequeue(out Action? work))
        {
            work();
        }

        Interlocked.Decrement(ref _workers);

        // Work added between the last look and the count going down has no worker of its own.
        if (!Pending.IsEmpty)
        {
            Start();
        }
    }
}

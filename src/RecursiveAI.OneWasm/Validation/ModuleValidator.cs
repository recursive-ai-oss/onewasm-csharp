using System.Runtime.ExceptionServices;
using RecursiveAI.OneWasm.Binary;

namespace RecursiveAI.OneWasm.Validation;

/// <summary>
/// Validates every function body of a module, on several threads when there is enough code for that to pay.
/// Bodies do not depend on each other, so the only thing threads could change is which error is reported: it is
/// the one of the first invalid function by position, as in sequence.
/// </summary>
internal static class ModuleValidator
{
    // Below this much code, waking threads costs about as much as it saves.
    private const int ParallelCodeBytes = 256 << 10;

    // The work a thread takes at a time: enough to make taking it cheap, little enough to share evenly.
    public const int ChunkBytes = 64 << 10;

    // A module comes from a web page, which should not get the whole machine.
    private const int MaxThreads = 4;

    // With onThisThread the calls of poll, which may stop the validation by throwing, come at the same places
    // every time.
    public static void Validate(
        ModuleData module, CancellationToken cancellationToken, Action? poll = null, bool onThisThread = false)
    {
        long code = 0;
        foreach (ByteRange body in module.Bodies)
        {
            code += body.Length;
        }

        int threads = onThisThread ? 1 : Threads(code);
        Validate(module, threads, ChunkBytes, cancellationToken, poll);
    }

    /// <summary>How many threads this much code is worth, this one among them.</summary>
    // One processor stays free for the thread that runs the page.
    public static int Threads(long codeBytes) =>
        codeBytes < ParallelCodeBytes ? 1 : Math.Clamp(Environment.ProcessorCount - 1, 1, MaxThreads);

    /// <summary>The same with the threads and chunk size given.</summary>
    internal static void Validate(
        ModuleData module, int threads, int chunkBytes, CancellationToken cancellationToken, Action? poll = null)
    {
        if (threads <= 1)
        {
            var walker = new CodeWalker(module);
            var sink = default(EmptySink);
            for (int i = module.ImportedFunctionCount; i < module.FunctionTypes.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                walker.Body(i, ref sink, cancellationToken, poll);
            }

            return;
        }

        new Shared(module, chunkBytes, poll, cancellationToken).Run(threads);
    }

    private sealed class Shared
    {
        private readonly ModuleData _module;
        private readonly CancellationToken _cancellationToken;
        private readonly Action? _poll;

        // Where each chunk of functions starts, and after the last one, where the functions end.
        private readonly List<int> _chunks = [];
        private readonly Lock _gate = new();
        private int _next = -1;

        // The first function known to fail, and why. Nothing after it needs to be looked at.
        private int _failed = int.MaxValue;
        private ExceptionDispatchInfo? _error;

        public Shared(ModuleData module, int chunkBytes, Action? poll, CancellationToken cancellationToken)
        {
            _poll = poll;
            _module = module;
            _cancellationToken = cancellationToken;
            int size = chunkBytes;
            for (int i = 0; i < module.Bodies.Length; i++)
            {
                if (size >= chunkBytes)
                {
                    _chunks.Add(module.ImportedFunctionCount + i);
                    size = 0;
                }

                size += module.Bodies[i].Length;
            }

            _chunks.Add(module.FunctionTypes.Length);
        }

        public void Run(int threads)
        {
            // The calling thread works too, so this finishes even when the thread pool has no thread to give.
            var options = new ParallelOptions { MaxDegreeOfParallelism = threads, TaskScheduler = TaskScheduler.Default };
            Parallel.For(0, threads, options, _ => Work());
            _cancellationToken.ThrowIfCancellationRequested();
            _error?.Throw();
        }

        private void Work()
        {
            var walker = new CodeWalker(_module);
            var sink = default(EmptySink);
            int chunk;
            while ((chunk = Interlocked.Increment(ref _next)) < _chunks.Count - 1)
            {
                for (int i = _chunks[chunk]; i < _chunks[chunk + 1]; i++)
                {
                    if (i > Volatile.Read(ref _failed) || _cancellationToken.IsCancellationRequested)
                    {
                        return;
                    }

                    try
                    {
                        walker.Body(i, ref sink, _cancellationToken, _poll);
                    }
                    catch (Exception error)
                    {
                        // Thrown again by Run, as it was; the walker is left in mid-body and is not reused.
                        lock (_gate)
                        {
                            if (i < _failed)
                            {
                                _failed = i;
                                _error = ExceptionDispatchInfo.Capture(error);
                            }
                        }

                        return;
                    }
                }
            }
        }
    }
}

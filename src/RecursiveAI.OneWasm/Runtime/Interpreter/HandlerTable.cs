using System.Runtime.CompilerServices;

namespace RecursiveAI.OneWasm.Runtime.Interpreter;

/// <summary>
/// Where the exceptions thrown in a translated function go. Entering and leaving a <c>try</c> costs nothing:
/// the instruction that threw is looked up here. Kept beside the instructions, so that calls carry nothing more.
/// </summary>
internal sealed class HandlerTable
{
    public static readonly ConditionalWeakTable<Instruction[], HandlerTable> OfCode = [];

    /// <summary>The instructions from here on, up to the next start, are directly in <see cref="Starts"/>' region.</summary>
    public required (int Pc, int Region)[] Starts { get; init; }

    public required Region[] Regions { get; init; }

    public required Clause[] Clauses { get; init; }

    public long Bytes => 128 + (Starts.LongLength * 8) + (Regions.LongLength * 12) + (Clauses.LongLength * 24);

    /// <summary>The innermost region of the instruction at <paramref name="pc"/>, or -1.</summary>
    public int Find(int pc)
    {
        int low = 0;
        int high = Starts.Length;
        while (low < high)
        {
            int middle = (low + high) >> 1;
            if (Starts[middle].Pc <= pc)
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }

        return low == 0 ? -1 : Starts[low - 1].Region;
    }
}

/// <summary>
/// The body of a <c>try</c> or <c>try_table</c>. <paramref name="Parent"/> is the region to ask when none of its
/// clauses match (the target, for <c>delegate</c>), or -1 for the caller.
/// </summary>
internal record struct Region(int Parent, int FirstClause, int LastClause);

/// <summary>One <c>catch</c>.</summary>
internal struct Clause
{
    /// <summary>The tag's index, or -1 to catch everything.</summary>
    public int Tag;

    /// <summary>Where the handler starts.</summary>
    public int Target;

    /// <summary>The slot the values go to.</summary>
    public int Slot;

    /// <summary>Whether the exception follows the values, as an <c>exnref</c>.</summary>
    public bool PushesException;

    /// <summary>For a handler with a <c>rethrow</c>, its block depth, under which the exception is kept; else 0.</summary>
    public int KeptDepth;

    /// <summary>The region's next clause, or -1.</summary>
    public int Next;
}

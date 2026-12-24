using System.Runtime.Intrinsics;

namespace RecursiveAI.OneWasm;

/// <summary>
/// Where instances live: it holds the limits, work budget and value stack of everything made in it. Use it
/// from one thread at a time; only <see cref="Terminate"/> may be called from any. Objects from different
/// stores cannot be mixed. The store keeps no reference to its instances or their functions, tables, memories
/// and globals: what nothing else reaches is garbage collected, and the bytes charged for it are given back.
/// </summary>
/// <remarks>
/// The typed <c>CreateFunction</c> overloads accept <see cref="int"/>, <see cref="long"/>, <see cref="float"/>,
/// <see cref="double"/>, <see cref="Vector128{T}"/> of <see cref="byte"/>, <see cref="WasmFunction"/>
/// (<c>funcref</c>) and <see cref="object"/> (<c>externref</c>), and throw <see cref="ArgumentException"/> for
/// other types. For more parameters or several results use a <see cref="WasmHostCallback"/>.
/// </remarks>
public sealed class WasmStore
{
    /// <summary>Makes an empty store.</summary>
    /// <param name="limits">Its bounds; <see cref="WasmLimits.Default"/> when null.</param>
    public WasmStore(WasmLimits? limits = null) => Limits = limits ?? WasmLimits.Default;

    /// <summary>The store's bounds.</summary>
    public WasmLimits Limits { get; }

    /// <summary>
    /// The work still allowed, counted at calls and loop turns; starts at <see cref="WasmLimits.MaxWork"/>.
    /// Set it to give a new budget. When it runs out a <see cref="WasmLimitException"/> is thrown.
    /// </summary>
    public long RemainingWork
    {
        get => throw new NotImplementedException();
        set => throw new NotImplementedException();
    }

    /// <summary>
    /// Bytes currently charged against <see cref="WasmLimits.MaxStoreBytes"/>. The charge for something no
    /// longer reachable is given back some time after it is garbage collected.
    /// </summary>
    public long AllocatedBytes => throw new NotImplementedException();

    /// <summary>
    /// Called while code runs, at a call or loop turn, each time another <see cref="CheckpointInterval"/> of
    /// work is done; default null. For a watchdog that stops code: an exception it throws passes through the
    /// running calls unchanged, and the store stays usable. It must not call into the store or change anything
    /// in it.
    /// </summary>
    public Action? Checkpoint { get; set; }

    /// <summary>The work between two calls of <see cref="Checkpoint"/>, at least 1. Default 10,000.</summary>
    /// <exception cref="ArgumentOutOfRangeException">Set below 1.</exception>
    public int CheckpointInterval
    {
        get;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            field = value;
        }
    } = 10_000;

    /// <summary>Whether <see cref="Terminate"/> was called.</summary>
    public bool IsTerminated => throw new NotImplementedException();

    /// <summary>
    /// Stops running code at its next call or loop turn with a <see cref="WasmLimitException"/>, and refuses
    /// later calls. May be called from any thread; it cannot be undone.
    /// </summary>
    public void Terminate() => throw new NotImplementedException();

    /// <summary>Links a module's imports, creates its memories, tables and globals, and runs its start function.</summary>
    /// <param name="module">The module.</param>
    /// <param name="imports">What it imports; may be null when it imports nothing.</param>
    /// <exception cref="WasmLinkException">An import is missing or has the wrong type.</exception>
    /// <exception cref="WasmTrapException">A segment is out of bounds or the start function trapped.</exception>
    /// <exception cref="WasmLimitException">A limit was reached.</exception>
    public WasmInstance Instantiate(WasmModule module, WasmImports? imports = null) => throw new NotImplementedException();

    /// <summary>
    /// <see cref="Instantiate(WasmModule, WasmImports?)"/> with the imports by position, one for each entry of
    /// <see cref="WasmModule.Imports"/> and in that order. Two entries with the same names can so be given
    /// different objects.
    /// </summary>
    /// <param name="module">The module.</param>
    /// <param name="imports">What it imports.</param>
    /// <exception cref="WasmLinkException">The count or a type does not match.</exception>
    /// <exception cref="WasmTrapException">A segment is out of bounds or the start function trapped.</exception>
    /// <exception cref="WasmLimitException">A limit was reached.</exception>
    public WasmInstance Instantiate(WasmModule module, IReadOnlyList<WasmExtern> imports) => throw new NotImplementedException();

    /// <summary>Makes a memory of zeroed pages.</summary>
    /// <exception cref="ArgumentException">The type is invalid.</exception>
    /// <exception cref="WasmLimitException">A limit was reached.</exception>
    public WasmMemory CreateMemory(WasmMemoryType type) => throw new NotImplementedException();

    /// <summary>Makes a table with every element set to <paramref name="initial"/>.</summary>
    /// <exception cref="ArgumentException">The type is invalid or the value does not match it.</exception>
    /// <exception cref="WasmLimitException">A limit was reached.</exception>
    public WasmTable CreateTable(WasmTableType type, WasmValue initial) => throw new NotImplementedException();

    /// <summary>Makes a global.</summary>
    /// <exception cref="ArgumentException">The value does not match the type.</exception>
    public WasmGlobal CreateGlobal(WasmGlobalType type, WasmValue value) => throw new NotImplementedException();

    /// <summary>Makes a host function that works on raw values; this is the fastest form.</summary>
    public WasmFunction CreateFunction(WasmFunctionType type, WasmHostCallback callback) => throw new NotImplementedException();

    /// <summary>Makes a host function from a delegate; see the remarks on <see cref="WasmStore"/>.</summary>
    public WasmFunction CreateFunction(Action function) => throw new NotImplementedException();

    /// <summary>Makes a host function from a delegate; see the remarks on <see cref="WasmStore"/>.</summary>
    public WasmFunction CreateFunction<TResult>(Func<TResult> function) => throw new NotImplementedException();

    /// <summary>Makes a host function from a delegate; see the remarks on <see cref="WasmStore"/>.</summary>
    public WasmFunction CreateFunction<T1>(Action<T1> function) => throw new NotImplementedException();

    /// <summary>Makes a host function from a delegate; see the remarks on <see cref="WasmStore"/>.</summary>
    public WasmFunction CreateFunction<T1, TResult>(Func<T1, TResult> function) => throw new NotImplementedException();

    /// <summary>Makes a host function from a delegate; see the remarks on <see cref="WasmStore"/>.</summary>
    public WasmFunction CreateFunction<T1, T2>(Action<T1, T2> function) => throw new NotImplementedException();

    /// <summary>Makes a host function from a delegate; see the remarks on <see cref="WasmStore"/>.</summary>
    public WasmFunction CreateFunction<T1, T2, TResult>(Func<T1, T2, TResult> function) => throw new NotImplementedException();

    /// <summary>Makes a host function from a delegate; see the remarks on <see cref="WasmStore"/>.</summary>
    public WasmFunction CreateFunction<T1, T2, T3>(Action<T1, T2, T3> function) => throw new NotImplementedException();

    /// <summary>Makes a host function from a delegate; see the remarks on <see cref="WasmStore"/>.</summary>
    public WasmFunction CreateFunction<T1, T2, T3, TResult>(Func<T1, T2, T3, TResult> function) => throw new NotImplementedException();

    /// <summary>Makes a host function from a delegate; see the remarks on <see cref="WasmStore"/>.</summary>
    public WasmFunction CreateFunction<T1, T2, T3, T4>(Action<T1, T2, T3, T4> function) => throw new NotImplementedException();

    /// <summary>Makes a host function from a delegate; see the remarks on <see cref="WasmStore"/>.</summary>
    public WasmFunction CreateFunction<T1, T2, T3, T4, TResult>(Func<T1, T2, T3, T4, TResult> function) => throw new NotImplementedException();
}

using System.Runtime.Intrinsics;
using RecursiveAI.OneWasm.Binary;
using RecursiveAI.OneWasm.Runtime;
using RecursiveAI.OneWasm.Types;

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
public sealed partial class WasmStore
{
    /// <summary>Makes an empty store.</summary>
    /// <param name="limits">Its bounds; <see cref="WasmLimits.Default"/> when null.</param>
    public WasmStore(WasmLimits? limits = null)
    {
        Limits = limits ?? WasmLimits.Default;
        _account = new Account(Limits.MaxStoreBytes);
        _reservations = new Account(
            Math.Min(Limits.MaxSharedMemoryReserve ?? long.MaxValue, WasmSharedMemory.MaxProcessReserve / 2));
        _stackCharge = new Charge(_account);
        _typeCharge = new Charge(_account);
        _heap = new ObjectHeap(_account, Limits.MaxStoreBytes);
        _reserve = Math.Max(0, Limits.MaxWork);
        _maxCallDepth = Limits.MaxCallDepth;
    }

    /// <summary>The store's bounds.</summary>
    public WasmLimits Limits { get; }

    private Action<long>? _workMeter;

    // RemainingWork when the meter was last told.
    private long _metered;

    /// <summary>
    /// Counts this store's work and memory against a budget of the host's as well, which refuses by throwing.
    /// <paramref name="work"/> is told the units done: when code returns or throws to the host, before it calls a
    /// host function, and at each checkpoint. <paramref name="memory"/> is <see cref="Account.Meter"/>.
    /// </summary>
    internal void SetMeter(Action<long> work, Action<long> memory)
    {
        _workMeter = work;
        _metered = RemainingWork;
        _account.Meter = memory;
    }

    private void ReportWork()
    {
        if (_workMeter is { } meter)
        {
            long left = RemainingWork;
            long done = _metered - left;
            if (done > 0)
            {
                // Noted first, so that work is never told twice, nor carried past a refusal.
                _metered = left;
                meter(done);
            }
        }
    }

    internal Account Account => _account;

    // How deep the calls from the host are, at least one.
    internal int HostNesting => Math.Max(1, _entries);

    /// <summary>
    /// The work still allowed, in the units of <see cref="WasmLimits.MaxWork"/>, where it starts.
    /// Set it to give a new budget. When it runs out a <see cref="WasmLimitException"/> is thrown.
    /// </summary>
    public long RemainingWork
    {
        get => _reserve + _fuel;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            ReportWork();
            EndSlice();
            _reserve = value;
            _metered = value;
        }
    }

    /// <summary>
    /// Bytes currently charged against <see cref="WasmLimits.MaxStoreBytes"/>, compiled code not among them. The charge for something no
    /// longer reachable is given back some time after it is garbage collected.
    /// </summary>
    public long AllocatedBytes => _account.Bytes;

    /// <summary>
    /// Called while code runs or a module is instantiated, at a call, loop turn or long search for an exception's
    /// handler, each time another <see cref="CheckpointInterval"/> of work is done, every so often while the functions
    /// called for the first time are made ready to run, and every few milliseconds while a thread is blocked in a
    /// wait; default null. While code runs, apart from waits, the calls come at the same work in every execution mode; one instruction
    /// that does more than an interval of work is followed by one call. For a watchdog that stops code: an exception it
    /// throws passes through the running calls unchanged, and the store stays usable. It must not call into the store
    /// or change anything in it; a memory's <see cref="WasmMemory.Buffer"/> read there may be a copy.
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
    public bool IsTerminated => _terminated;

    /// <summary>
    /// Stops running code at its next unit of work with a <see cref="WasmLimitException"/>, and refuses
    /// later calls. May be called from any thread; it cannot be undone.
    /// </summary>
    public void Terminate()
    {
        _terminated = true;
        _attention = true;
        _requests.Stopped = true;
    }

    /// <summary>
    /// Whether <c>memory.atomic.wait32</c> and <c>wait64</c> may block the thread that runs the store; if not they
    /// trap, as on a thread that must stay responsive. Default true.
    /// </summary>
    public bool CanWait { get; set; } = true;

    /// <summary>Makes a tag, to give to modules that import one or to throw from host functions.</summary>
    /// <param name="type">What its exceptions carry.</param>
    /// <exception cref="WasmLimitException">A limit was reached.</exception>
    public WasmTag CreateTag(WasmTagType type)
    {
        ArgumentNullException.ThrowIfNull(type);
        var charge = new Charge(_account);
        charge.Grow(96 + type.Parameters.Length);
        return new WasmTag(this, type) { Charge = charge };
    }

    /// <summary>Links a module's imports, creates its memories, tables and globals, and runs its start function.</summary>
    /// <param name="module">The module.</param>
    /// <param name="imports">What it imports; may be null when it imports nothing.</param>
    /// <exception cref="WasmLinkException">An import is missing or has the wrong type.</exception>
    /// <exception cref="WasmTrapException">A segment is out of bounds or the start function trapped.</exception>
    /// <exception cref="WasmLimitException">A limit was reached.</exception>
    public WasmInstance Instantiate(WasmModule module, WasmImports? imports = null)
    {
        ArgumentNullException.ThrowIfNull(module);
        ImportEntry[] needed = module.Data.Imports;
        var values = new WasmExtern[needed.Length];
        for (int i = 0; i < needed.Length; i++)
        {
            if (imports is null || !imports.TryGet(needed[i].Module, needed[i].Name, out WasmExtern? value))
            {
                throw new WasmLinkException($"Missing import: {needed[i].Module}.{needed[i].Name}.");
            }

            values[i] = value;
        }

        return Link(module, values);
    }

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
    public WasmInstance Instantiate(WasmModule module, IReadOnlyList<WasmExtern> imports)
    {
        ArgumentNullException.ThrowIfNull(module);
        ArgumentNullException.ThrowIfNull(imports);
        if (imports.Count != module.Data.Imports.Length)
        {
            throw new WasmLinkException($"The module has {module.Data.Imports.Length} imports, not {imports.Count}.");
        }

        return Link(module, imports);
    }

    /// <summary>
    /// Makes a memory of zeroed pages. A shared type must declare a maximum; its bytes are a new
    /// <see cref="WasmSharedMemory"/>.
    /// </summary>
    /// <exception cref="ArgumentException">The type is invalid.</exception>
    /// <exception cref="WasmLimitException">A limit was reached.</exception>
    public WasmMemory CreateMemory(WasmMemoryType type)
    {
        ArgumentNullException.ThrowIfNull(type);
        ulong most = type.Is64 ? 1UL << 48 : 65536;
        if (type.Minimum > most || type.Maximum > most || type.Maximum < type.Minimum
            || (type.Shared && type.Maximum is null))
        {
            throw new ArgumentException("Not a memory type.", nameof(type));
        }

        if (type.Shared)
        {
            return new WasmMemory(this, WasmSharedMemory.Create(type, _account, _reservations));
        }

        // The size in bytes is worked out only once the pages are known to fit.
        var charge = new Charge(_account);
        long bytes = (long)Math.Min(type.Minimum, WasmMemory.MaxPages) * WasmMemory.PageSize;
        if (type.Minimum > WasmMemory.MaxPages || !charge.TryResize(bytes))
        {
            throw new WasmLimitException(WasmLimitKind.Memory, "The store's memory limit is reached.");
        }

        try
        {
            return new WasmMemory(this, new byte[bytes], type.Maximum, charge) { Is64 = type.Is64 };
        }
        catch (OutOfMemoryException)
        {
            charge.TryResize(0);
            throw new WasmLimitException(WasmLimitKind.Memory, "A memory could not be allocated.");
        }
    }

    /// <summary>
    /// This store's view of a shared memory made by another, to import into its modules. It costs this store
    /// nothing until it grows the memory.
    /// </summary>
    /// <param name="shared">The memory to share.</param>
    public WasmMemory ImportMemory(WasmSharedMemory shared)
    {
        ArgumentNullException.ThrowIfNull(shared);
        return new WasmMemory(this, shared);
    }

    /// <summary>Makes a table with every element set to <paramref name="initial"/>.</summary>
    /// <exception cref="ArgumentException">The type is invalid or the value does not match it.</exception>
    /// <exception cref="WasmLimitException">A limit was reached.</exception>
    public WasmTable CreateTable(WasmTableType type, WasmValue initial)
    {
        ArgumentNullException.ThrowIfNull(type);
        if (!type.ElementType.IsReference || type.Maximum < type.Minimum || (!type.Is64 && type.Maximum > uint.MaxValue))
        {
            throw new ArgumentException("Not a table type.", nameof(type));
        }

        CheckValue(initial, type.ElementType, nameof(initial));
        if (type.Minimum > (ulong)Math.Min(Limits.MaxTableElements, Array.MaxLength))
        {
            throw new WasmLimitException(WasmLimitKind.TableSize, "The table is larger than the limit.");
        }

        var charge = new Charge(_account);
        charge.Grow((long)type.Minimum * 8);
        WasmTable table;
        try
        {
            table = new WasmTable(this, type, (int)type.Minimum, charge);
        }
        catch (OutOfMemoryException)
        {
            charge.TryResize(0);
            throw new WasmLimitException(WasmLimitKind.Memory, "A table could not be allocated.");
        }

        if (initial.Reference is { } value)
        {
            table.Elements.Fill(value);
        }

        return table;
    }

    /// <summary>Makes a global.</summary>
    /// <exception cref="ArgumentException">The value does not match the type.</exception>
    /// <exception cref="WasmLimitException">A limit was reached.</exception>
    public WasmGlobal CreateGlobal(WasmGlobalType type, WasmValue value)
    {
        ArgumentNullException.ThrowIfNull(type);
        CheckValue(value, type.ValueType, nameof(value));
        var charge = new Charge(_account);
        charge.Grow(64);
        return new WasmGlobal(this, type)
        {
            Low = value.RawLow,
            High = value.RawHigh,
            Reference = value.Reference,
            Charge = charge,
        };
    }

    /// <summary>Makes a host function that works on raw values; this is the fastest form.</summary>
    /// <exception cref="WasmLimitException">A limit was reached.</exception>
    public WasmFunction CreateFunction(WasmFunctionType type, WasmHostCallback callback)
    {
        ArgumentNullException.ThrowIfNull(type);
        ArgumentNullException.ThrowIfNull(callback);
        var charge = new Charge(_account);
        charge.Grow(160);
        TypeDefinition defined = type.Definition ?? TypeDefinition.Of(type);
        return new WasmFunction(this, type, 0) { Host = callback, DefinedType = defined, Charge = charge };
    }

    /// <summary>Makes a host function from a delegate; see the remarks on <see cref="WasmStore"/>.</summary>
    /// <exception cref="WasmLimitException">A limit was reached.</exception>
    public WasmFunction CreateFunction(Action function)
    {
        ArgumentNullException.ThrowIfNull(function);
        return CreateFunction(
            new WasmFunctionType([], []),
            (_, _, _) => function());
    }

    /// <summary>Makes a host function from a delegate; see the remarks on <see cref="WasmStore"/>.</summary>
    /// <exception cref="ArgumentException">A type argument is not a WebAssembly type.</exception>
    /// <exception cref="WasmLimitException">A limit was reached.</exception>
    public WasmFunction CreateFunction<TResult>(Func<TResult> function)
    {
        ArgumentNullException.ThrowIfNull(function);
        return CreateFunction(
            new WasmFunctionType([], [HostTypes.TypeOf<TResult>()]),
            (_, _, results) => results[0] = HostTypes.To(function()));
    }

    /// <summary>Makes a host function from a delegate; see the remarks on <see cref="WasmStore"/>.</summary>
    /// <exception cref="ArgumentException">A type argument is not a WebAssembly type.</exception>
    /// <exception cref="WasmLimitException">A limit was reached.</exception>
    public WasmFunction CreateFunction<T1>(Action<T1> function)
    {
        ArgumentNullException.ThrowIfNull(function);
        return CreateFunction(
            new WasmFunctionType([HostTypes.TypeOf<T1>()], []),
            (_, arguments, _) => function(HostTypes.From<T1>(arguments[0])));
    }

    /// <summary>Makes a host function from a delegate; see the remarks on <see cref="WasmStore"/>.</summary>
    /// <exception cref="ArgumentException">A type argument is not a WebAssembly type.</exception>
    /// <exception cref="WasmLimitException">A limit was reached.</exception>
    public WasmFunction CreateFunction<T1, TResult>(Func<T1, TResult> function)
    {
        ArgumentNullException.ThrowIfNull(function);
        return CreateFunction(
            new WasmFunctionType([HostTypes.TypeOf<T1>()], [HostTypes.TypeOf<TResult>()]),
            (_, arguments, results) => results[0] = HostTypes.To(function(HostTypes.From<T1>(arguments[0]))));
    }

    /// <summary>Makes a host function from a delegate; see the remarks on <see cref="WasmStore"/>.</summary>
    /// <exception cref="ArgumentException">A type argument is not a WebAssembly type.</exception>
    /// <exception cref="WasmLimitException">A limit was reached.</exception>
    public WasmFunction CreateFunction<T1, T2>(Action<T1, T2> function)
    {
        ArgumentNullException.ThrowIfNull(function);
        return CreateFunction(
            new WasmFunctionType([HostTypes.TypeOf<T1>(), HostTypes.TypeOf<T2>()], []),
            (_, arguments, _) => function(HostTypes.From<T1>(arguments[0]), HostTypes.From<T2>(arguments[1])));
    }

    /// <summary>Makes a host function from a delegate; see the remarks on <see cref="WasmStore"/>.</summary>
    /// <exception cref="ArgumentException">A type argument is not a WebAssembly type.</exception>
    /// <exception cref="WasmLimitException">A limit was reached.</exception>
    public WasmFunction CreateFunction<T1, T2, TResult>(Func<T1, T2, TResult> function)
    {
        ArgumentNullException.ThrowIfNull(function);
        return CreateFunction(
            new WasmFunctionType([HostTypes.TypeOf<T1>(), HostTypes.TypeOf<T2>()], [HostTypes.TypeOf<TResult>()]),
            (_, arguments, results) => results[0] = HostTypes.To(function(HostTypes.From<T1>(arguments[0]), HostTypes.From<T2>(arguments[1]))));
    }

    /// <summary>Makes a host function from a delegate; see the remarks on <see cref="WasmStore"/>.</summary>
    /// <exception cref="ArgumentException">A type argument is not a WebAssembly type.</exception>
    /// <exception cref="WasmLimitException">A limit was reached.</exception>
    public WasmFunction CreateFunction<T1, T2, T3>(Action<T1, T2, T3> function)
    {
        ArgumentNullException.ThrowIfNull(function);
        return CreateFunction(
            new WasmFunctionType([HostTypes.TypeOf<T1>(), HostTypes.TypeOf<T2>(), HostTypes.TypeOf<T3>()], []),
            (_, arguments, _) => function(HostTypes.From<T1>(arguments[0]), HostTypes.From<T2>(arguments[1]), HostTypes.From<T3>(arguments[2])));
    }

    /// <summary>Makes a host function from a delegate; see the remarks on <see cref="WasmStore"/>.</summary>
    /// <exception cref="ArgumentException">A type argument is not a WebAssembly type.</exception>
    /// <exception cref="WasmLimitException">A limit was reached.</exception>
    public WasmFunction CreateFunction<T1, T2, T3, TResult>(Func<T1, T2, T3, TResult> function)
    {
        ArgumentNullException.ThrowIfNull(function);
        return CreateFunction(
            new WasmFunctionType([HostTypes.TypeOf<T1>(), HostTypes.TypeOf<T2>(), HostTypes.TypeOf<T3>()], [HostTypes.TypeOf<TResult>()]),
            (_, arguments, results) => results[0] = HostTypes.To(function(HostTypes.From<T1>(arguments[0]), HostTypes.From<T2>(arguments[1]), HostTypes.From<T3>(arguments[2]))));
    }

    /// <summary>Makes a host function from a delegate; see the remarks on <see cref="WasmStore"/>.</summary>
    /// <exception cref="ArgumentException">A type argument is not a WebAssembly type.</exception>
    /// <exception cref="WasmLimitException">A limit was reached.</exception>
    public WasmFunction CreateFunction<T1, T2, T3, T4>(Action<T1, T2, T3, T4> function)
    {
        ArgumentNullException.ThrowIfNull(function);
        return CreateFunction(
            new WasmFunctionType([HostTypes.TypeOf<T1>(), HostTypes.TypeOf<T2>(), HostTypes.TypeOf<T3>(), HostTypes.TypeOf<T4>()], []),
            (_, arguments, _) => function(HostTypes.From<T1>(arguments[0]), HostTypes.From<T2>(arguments[1]), HostTypes.From<T3>(arguments[2]), HostTypes.From<T4>(arguments[3])));
    }

    /// <summary>Makes a host function from a delegate; see the remarks on <see cref="WasmStore"/>.</summary>
    /// <exception cref="ArgumentException">A type argument is not a WebAssembly type.</exception>
    /// <exception cref="WasmLimitException">A limit was reached.</exception>
    public WasmFunction CreateFunction<T1, T2, T3, T4, TResult>(Func<T1, T2, T3, T4, TResult> function)
    {
        ArgumentNullException.ThrowIfNull(function);
        return CreateFunction(
            new WasmFunctionType([HostTypes.TypeOf<T1>(), HostTypes.TypeOf<T2>(), HostTypes.TypeOf<T3>(), HostTypes.TypeOf<T4>()], [HostTypes.TypeOf<TResult>()]),
            (_, arguments, results) => results[0] = HostTypes.To(function(HostTypes.From<T1>(arguments[0]), HostTypes.From<T2>(arguments[1]), HostTypes.From<T3>(arguments[2]), HostTypes.From<T4>(arguments[3]))));
    }
}

using System.Runtime.CompilerServices;
using RecursiveAI.OneEcma;
using RecursiveAI.OneWasm.Runtime;

namespace RecursiveAI.OneWasm.JavaScript;

/// <summary>
/// What one engine shares between its realms: the store and the object caches of the JavaScript API, section
/// "WebAssembly JS Object Caches". The caches are weak in the WebAssembly object, so an instance nothing reaches
/// is collected together with its JavaScript objects.
/// </summary>
internal sealed partial class EngineState
{
    // The work between two charges to the engine, and two looks at its stop requests, while code runs without
    // calling out (see Work).
    private const int WorkPerStopCheck = 100_000;

    private const int StepsPerLook = 4096;

    // The engine, unless it has been told to stop: then whatever of WebAssembly is running ends here, with nothing
    // more asked of the engine. It drops what is thrown and ends the run for its own reason (Terminate, Interrupt,
    // the wall clock or a cancellation), which a replay follows without running this code.
    private static ScriptEngine? Running(WeakReference<ScriptEngine> weak)
    {
        if (!weak.TryGetTarget(out ScriptEngine? engine))
        {
            return null;
        }

        engine.StopToken.ThrowIfCancellationRequested();
        return engine;
    }

    public EngineState(ScriptEngine engine, WasmLimits limits, WasmExecutionMode executionMode)
    {
        Limits = limits;
        Compiles = new EngineCompiles(limits);
        Store = new WasmStore(limits) { CheckpointInterval = WorkPerStopCheck, ExecutionMode = executionMode };

        // WebAssembly's work and memory count against the budget of the script that runs it: a unit of work is a
        // step. A limit reached there ends the run as it does in script. What the engine calls here it records, so
        // that a replay stops at the same place.
        // Weakly: what the store has charged can outlive it for a while, and must not keep the engine alive.
        var weak = new WeakReference<ScriptEngine>(engine);
        Store.SetMeter(
            units => Running(weak)?.ChargeSteps(units),
            bytes =>
            {
                if (bytes > 0)
                {
                    Running(weak)?.ChargeMemory(bytes);
                }
                else if (weak.TryGetTarget(out ScriptEngine? owner) && !owner.IsTerminated)
                {
                    // Given back without a look for a stop: a growth that a stop ends gives back its charge on
                    // the way out, and the engine has to hear of it.
                    owner.ReleaseMemory(-bytes);
                }
            });

        // Compiling and other long steps do no work that is charged. The engine looks for a deadline it has not
        // been told of when 4,096 more steps are spent.
        Store.Checkpoint = () => Running(weak)?.ChargeSteps(StepsPerLook);

        JsRealm realm = engine.MainRealm;
        MaxStringLength = (int)realm.Call(realm.Evaluate(LongestString, "webassembly"), JsValue.Undefined).AsNumber;
    }

    // The host cannot read the engine's limit on string length, so it is measured: a concatenation is refused
    // exactly when it would be longer, and until something reads its characters it costs a few bytes, whatever
    // its length. Powers of two first, then the largest sum of them that is accepted. Plain objects
    // without a prototype hold them: nothing the page changed is asked.
    private const string LongestString = """
        (() => {
          let powers = null;
          try { for (let p = 'a';; p = p + p) powers = { __proto__: null, p, rest: powers }; } catch {}
          let all = '';
          for (; powers !== null; powers = powers.rest) { try { all = all + powers.p; } catch {} }
          return all.length;
        })
        """;

    // The API's own loops are over what a module declares, which can be millions; the engine does not see them.
    private const long ItemsPerLook = 64 << 10;

    private long _items;

    /// <summary>
    /// Looks for the engine's stop requests once every so many items of a module that are turned into script's
    /// values, or passed over while looking for some: counted, so that a replay looks at the same places.
    /// </summary>
    public void Passing(long items)
    {
        _items += items;
        if (_items >= ItemsPerLook)
        {
            _items = 0;
            Store.Checkpoint?.Invoke();
        }
    }

    public WasmLimits Limits { get; }

    /// <summary>The longest string script can make, which the string builtins keep to.</summary>
    public int MaxStringLength { get; }

    public WasmStore Store { get; }

    public EngineCompiles Compiles { get; }

    /// <summary>The one function object of each WebAssembly function.</summary>
    public ConditionalWeakTable<WasmFunction, JsObject> Functions { get; } = [];

    /// <summary>The reverse of <see cref="Functions"/>: which function objects are exported functions.</summary>
    public ConditionalWeakTable<JsObject, WasmFunction> ExportedFunctions { get; } = [];

    /// <summary>The names of host functions made for imports: the index of the import among the functions.</summary>
    public ConditionalWeakTable<WasmFunction, string> HostFunctionNames { get; } = [];

    /// <summary>The one Exported GC Object of each structure or array that script has seen.</summary>
    public ConditionalWeakTable<WasmObject, JsObject> Objects { get; } = [];

    /// <summary>The reverse of <see cref="Objects"/>.</summary>
    public ConditionalWeakTable<JsObject, WasmObject> ExportedObjects { get; } = [];

    public ConditionalWeakTable<WasmMemory, MemoryBox> Memories { get; } = [];

    public ConditionalWeakTable<WasmTable, JsObject> Tables { get; } = [];

    public ConditionalWeakTable<WasmGlobal, JsObject> Globals { get; } = [];
}

// The .NET objects behind the platform objects of the API.
internal sealed record ModuleBox(WasmModule Module, CompileOptions Options);

internal sealed record InstanceBox(JsObject Exports);

internal sealed record TableBox(WasmTable Table);

internal sealed record GlobalBox(WasmGlobal Global);

/// <summary>
/// A <c>Memory</c> made with <c>shared: true</c>, which is for script alone: no module that uses a shared memory
/// compiles for script, and no other may import one. Loaders make one for its buffer, to sleep with
/// <c>Atomics.wait</c>.
/// </summary>
internal sealed record ScriptSharedMemory(JsObject Buffer, ulong Pages, bool Is64);

/// <summary>A memory, its <c>Memory</c> object and the <c>ArrayBuffer</c> over its current bytes.</summary>
internal sealed class MemoryBox
{
    // The detach key of the JavaScript API, "create a fixed length memory buffer".
    private static readonly JsValue DetachKey = JsValue.FromString("WebAssembly.Memory");

    private readonly JsRealm _realm;
    private JsObject? _buffer;

    public MemoryBox(JsRealm realm, WasmMemory memory)
    {
        _realm = realm;
        Memory = memory;
        memory.Grown += _ => Detach();
    }

    public WasmMemory Memory { get; }

    public JsObject? Object { get; set; }

    /// <summary>The buffer over the memory's bytes, without a copy; a new one after the memory grew.</summary>
    public JsObject Buffer
    {
        get
        {
            // Script may have detached it: ArrayBuffer.prototype.transfer must refuse a keyed buffer, but an
            // engine that does not check the key leaves the memory itself untouched.
            if (_buffer is null || JsRealm.IsDetached(_buffer))
            {
                // The bytes are the memory's, which the engine was charged for when the memory was made or grew.
                _buffer = _realm.NewArrayBuffer(Memory.Buffer, charge: false);
                JsRealm.SetDetachKey(_buffer, DetachKey);
            }

            return _buffer;
        }
    }

    // "Refresh the memory buffer", after grow(), the memory.grow instruction, or a growth by the host.
    private void Detach()
    {
        if (_buffer is not null)
        {
            _realm.Detach(_buffer, DetachKey);
            _buffer = null;
        }
    }
}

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
    // The work between two looks at the engine's stop requests (see Work). A unit of code that keeps missing the
    // processor's cache can take 10 microseconds, so this bounds what a stop is late by to about a second; each
    // look itself takes about 10 microseconds.
    private const int WorkPerStopCheck = 100_000;

    public EngineState(ScriptEngine engine, WasmLimits limits, WasmExecutionMode executionMode)
    {
        Limits = limits;
        Compiles = new EngineCompiles(limits);
        Store = new WasmStore(limits) { CheckpointInterval = WorkPerStopCheck, ExecutionMode = executionMode };

        // The engine looks for Terminate, Interrupt, cancellation and the deadline when script has used up a
        // chunk of 4,096 steps, so running that many steps makes it look now. The call is made every time, not
        // only when a stop is pending: a replay must make the same calls as the recording. The function lives in
        // the main realm, which is never released, so the store does not keep another realm alive.
        JsRealm realm = engine.MainRealm;
        JsValue lookForStop = realm.Evaluate("(() => { for (let i = 0; i < 4096; i++) {} })", "webassembly");
        Store.Checkpoint = () => realm.Call(lookForStop, JsValue.Undefined);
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
                // The bytes are the memory's, which the store charges against WasmLimits.MaxStoreBytes. The engine
                // would charge them again for every new buffer and never give that back, so the adoption is billed to
                // a budget of its own. Nothing but that call may run inside: script there would get fresh limits.
                // One buffer must still fit in MaxAllocatedBytes, else the run ends as for new ArrayBuffer(n).
                byte[] bytes = Memory.Buffer;
                JsObject? made = null;
                _realm.Engine.RunWithBudget(() => made = _realm.NewArrayBuffer(bytes), freshAllocation: true);
                _buffer = made!;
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

namespace RecursiveAI.OneWasm;

/// <summary>An export of an instance.</summary>
/// <param name="Name">The export's name.</param>
/// <param name="Value">The exported object.</param>
public sealed record WasmExport(string Name, WasmExtern Value);

/// <summary>An instantiated module.</summary>
public sealed class WasmInstance
{
    internal WasmInstance(WasmStore store, WasmModule module)
    {
        Store = store;
        Module = module;
    }

    /// <summary>The store it lives in.</summary>
    public WasmStore Store { get; }

    /// <summary>The module it was made from.</summary>
    public WasmModule Module { get; }

    /// <summary>The exports, in module order.</summary>
    public IReadOnlyList<WasmExport> Exports => throw new NotImplementedException();

    /// <summary>Looks an export up by name.</summary>
    public bool TryGetExport(string name, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out WasmExtern? value) =>
        throw new NotImplementedException();

    /// <summary>An exported function.</summary>
    /// <exception cref="ArgumentException">There is no function export of that name.</exception>
    public WasmFunction GetFunction(string name) => Get<WasmFunction>(name);

    /// <summary>An exported memory.</summary>
    /// <exception cref="ArgumentException">There is no memory export of that name.</exception>
    public WasmMemory GetMemory(string name) => Get<WasmMemory>(name);

    /// <summary>An exported table.</summary>
    /// <exception cref="ArgumentException">There is no table export of that name.</exception>
    public WasmTable GetTable(string name) => Get<WasmTable>(name);

    /// <summary>An exported global.</summary>
    /// <exception cref="ArgumentException">There is no global export of that name.</exception>
    public WasmGlobal GetGlobal(string name) => Get<WasmGlobal>(name);

    private T Get<T>(string name)
        where T : WasmExtern =>
        TryGetExport(name, out WasmExtern? value) && value is T typed
            ? typed
            : throw new ArgumentException($"No such export: {name}.", nameof(name));
}

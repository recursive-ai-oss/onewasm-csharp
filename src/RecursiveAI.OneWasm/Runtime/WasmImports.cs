using System.Diagnostics.CodeAnalysis;

namespace RecursiveAI.OneWasm;

/// <summary>What to provide for a module's imports, by their two names.</summary>
public sealed class WasmImports
{
    private readonly Dictionary<(string Module, string Name), WasmExtern> _entries = [];

    /// <summary>Provides one import, replacing any earlier one of the same names.</summary>
    public WasmImports Add(string module, string name, WasmExtern value)
    {
        ArgumentNullException.ThrowIfNull(module);
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(value);
        _entries[(module, name)] = value;
        return this;
    }

    /// <summary>Provides every export of an instance under <paramref name="module"/>, to link modules together.</summary>
    public WasmImports AddInstance(string module, WasmInstance instance)
    {
        ArgumentNullException.ThrowIfNull(instance);
        foreach (WasmExport export in instance.Exports)
        {
            Add(module, export.Name, export.Value);
        }

        return this;
    }

    /// <summary>Looks an import up.</summary>
    public bool TryGet(string module, string name, [NotNullWhen(true)] out WasmExtern? value) =>
        _entries.TryGetValue((module, name), out value);
}

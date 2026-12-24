using RecursiveAI.OneWasm.Types;

namespace RecursiveAI.OneWasm.JavaScript;

/// <summary>
/// What a compile asked the JavaScript API to supply: sets of builtin functions, and a module name whose
/// imports are string constants (WebAssembly JavaScript Interface, "Builtins").
/// </summary>
internal sealed class CompileOptions
{
    private readonly bool _duplicate;
    private readonly bool _jsString;
    private readonly bool _jsSlashString;

    public CompileOptions(string[] builtinSets, string? stringModule)
    {
        _duplicate = builtinSets.Distinct(StringComparer.Ordinal).Count() != builtinSets.Length;

        // Both names stand for the string builtins and are enabled apart; unknown names are ignored.
        _jsString = builtinSets.Contains("js-string");
        _jsSlashString = builtinSets.Contains("js/string");
        StringModule = stringModule;
    }

    public static CompileOptions None { get; } = new([], null);

    public string? StringModule { get; }

    public StringBuiltin? Builtin(string module, string name) =>
        ((_jsString && module == "wasm:js-string") || (_jsSlashString && module == "wasm:js/string"))
            ? StringBuiltins.Find(name)
            : null;

    /// <summary>Whether an import is filled in without the import object.</summary>
    public bool Supplies(string module, string name) => module == StringModule || Builtin(module, name) is not null;

    /// <summary>"Validate builtins and imported string for a WebAssembly module": why it fails, or null.</summary>
    public string? Problem(WasmModule module)
    {
        if (_duplicate)
        {
            return "A builtin set is named twice.";
        }

        foreach ((string from, string name, WasmExternType type) in module.Imports)
        {
            bool fits = true;
            if (from == StringModule)
            {
                // An immutable (ref extern) global has to match the import.
                fits = type is WasmGlobalType { Mutable: false } global
                    && new WasmValueType(0x6F, nonNull: true).Matches(global.ValueType);
            }
            else if (Builtin(from, name) is { } builtin)
            {
                fits = type is WasmFunctionType { Definition: { } wanted }
                    && builtin.Type.Definition!.IsSubtypeOf(wanted);
            }

            if (!fits)
            {
                return $"Import \"{from}\" \"{name}\" does not have the type of what the compile options supply.";
            }
        }

        return null;
    }
}

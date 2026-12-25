namespace RecursiveAI.OneWasm;

/// <summary>
/// A host function working on raw values. It may call functions of the same store, also ones that lead back to
/// it, and may grow memories; its arguments and results stay valid across such calls.
/// </summary>
/// <param name="caller">Who is calling.</param>
/// <param name="arguments">The arguments, matching the function type. Valid only during the call.</param>
/// <param name="results">
/// To be filled with the results; each starts as its type's default. A value of the wrong type makes the call
/// throw <see cref="InvalidOperationException"/>. Valid only during the call.
/// </param>
public delegate void WasmHostCallback(WasmCaller caller, ReadOnlySpan<WasmValue> arguments, Span<WasmValue> results);

/// <summary>Who is calling a host function.</summary>
public readonly ref struct WasmCaller
{
    internal WasmCaller(WasmStore store, WasmInstance? instance)
    {
        Store = store;
        Instance = instance;
    }

    /// <summary>The store the call runs in.</summary>
    public WasmStore Store { get; }

    /// <summary>The instance whose code made the call, or null when the host called the function directly.</summary>
    public WasmInstance? Instance { get; }
}

/// <summary>
/// A function in a store. There is one object per function, so references can be compared with
/// <see cref="object.ReferenceEquals"/>.
/// </summary>
public sealed class WasmFunction : WasmExtern
{
    internal WasmFunction(WasmStore store, WasmFunctionType type, int index)
        : base(store)
    {
        FunctionType = type;
        Index = index;
    }

    /// <summary>The instance that defines it, or null for a host function.</summary>
    internal WasmInstance? Instance;

    internal WasmHostCallback? Host { get; init; }

    /// <summary>Set on a host function that may pause its caller; before any instance imports it.</summary>
    internal bool Suspends { get; set; }

    /// <summary>Its defined type, which calls through tables and casts compare.</summary>
    internal Types.TypeDefinition DefinedType { get; init; } = null!;

    /// <summary>A host function's part of the store's bytes; an instance's functions are in its own.</summary>
    internal Runtime.Charge? Charge { get; init; }

    /// <summary>Its translation, made at the first call.</summary>
    internal Runtime.Interpreter.FunctionCode? Code { get; set; }

    /// <summary>Its compiled code, once its instance has been charged for it.</summary>
    internal Runtime.Compiled.CompiledBody? Compiled { get; set; }

    /// <summary>Set when the store's limit refused the compiled code, so that it is not asked again.</summary>
    internal bool NotCompilable { get; set; }

    /// <summary>The parameter and result types.</summary>
    public WasmFunctionType FunctionType { get; }

    /// <summary>
    /// Its index in the function index space of the module that defines it (the JavaScript API's function
    /// name), or 0 for a host function.
    /// </summary>
    public int Index { get; }

    /// <inheritdoc/>
    public override WasmExternType Type => FunctionType;

    /// <summary>Calls the function and returns its results.</summary>
    /// <remarks>
    /// Calling from inside a host function of the same store is supported, to any depth the limits allow: the
    /// nested call shares the store's call depth, stack, work budget and the outermost call's time limit.
    /// </remarks>
    /// <exception cref="ArgumentException">The arguments do not match the type, or belong to another store.</exception>
    /// <exception cref="WasmTrapException">Execution trapped.</exception>
    /// <exception cref="WasmLimitException">A limit was reached.</exception>
    public WasmValue[] Invoke(params ReadOnlySpan<WasmValue> arguments)
    {
        var results = new WasmValue[FunctionType.Results.Length];
        Store.Invoke(this, arguments, results);
        return results;
    }

    /// <summary>Calls the function, writing the results into <paramref name="results"/> without allocating an array.</summary>
    /// <exception cref="ArgumentException">
    /// The arguments or the length of <paramref name="results"/> do not match the type.
    /// </exception>
    /// <exception cref="WasmTrapException">Execution trapped.</exception>
    /// <exception cref="WasmLimitException">A limit was reached.</exception>
    public void Call(ReadOnlySpan<WasmValue> arguments, Span<WasmValue> results) =>
        Store.Invoke(this, arguments, results);
}

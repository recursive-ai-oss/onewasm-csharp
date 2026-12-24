using RecursiveAI.OneWasm.Binary;

namespace RecursiveAI.OneWasm;

/// <summary>An import a module needs.</summary>
/// <param name="Module">The first of its two names.</param>
/// <param name="Name">The second of its two names.</param>
/// <param name="Type">What must be provided.</param>
public sealed record WasmImportDescriptor(string Module, string Name, WasmExternType Type);

/// <summary>An export a module offers.</summary>
/// <param name="Name">The export's name.</param>
/// <param name="Type">What it is.</param>
public sealed record WasmExportDescriptor(string Name, WasmExternType Type);

/// <summary>A custom section, which the engine carries but does not interpret.</summary>
/// <param name="Name">The section's name.</param>
/// <param name="Data">The bytes after the name.</param>
public sealed record WasmCustomSection(string Name, ReadOnlyMemory<byte> Data);

/// <summary>
/// A compiled module: decoded and validated, immutable, safe to share between threads, and not tied to any
/// <see cref="WasmStore"/>.
/// </summary>
public sealed class WasmModule
{
    private WasmModule(ModuleData data) => Data = data;

    /// <summary>The imports, in module order.</summary>
    public IReadOnlyList<WasmImportDescriptor> Imports => throw new NotImplementedException();

    /// <summary>The exports, in module order.</summary>
    public IReadOnlyList<WasmExportDescriptor> Exports => throw new NotImplementedException();

    /// <summary>The custom sections, in module order.</summary>
    public IReadOnlyList<WasmCustomSection> CustomSections => throw new NotImplementedException();

    internal ModuleData Data { get; }

    /// <summary>Decodes and validates a binary module. The bytes are copied.</summary>
    /// <param name="bytes">The module in the binary format.</param>
    /// <param name="limits">Bounds on the module; <see cref="WasmLimits.Default"/> when null.</param>
    /// <exception cref="WasmCompileException">The module is malformed or invalid.</exception>
    /// <exception cref="WasmLimitException">The module exceeds a limit.</exception>
    public static WasmModule Compile(ReadOnlySpan<byte> bytes, WasmLimits? limits = null) =>
        throw new NotImplementedException();

    /// <summary>
    /// <see cref="Compile"/> on the thread pool. The bytes are copied before this returns, so the caller may
    /// reuse the buffer at once.
    /// </summary>
    /// <exception cref="WasmCompileException">The module is malformed or invalid.</exception>
    /// <exception cref="WasmLimitException">The module exceeds a limit.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    public static Task<WasmModule> CompileAsync(
        ReadOnlyMemory<byte> bytes, WasmLimits? limits = null, CancellationToken cancellationToken = default) =>
        throw new NotImplementedException();

    /// <summary>Whether <see cref="Compile"/> would succeed.</summary>
    public static bool Validate(ReadOnlySpan<byte> bytes, WasmLimits? limits = null) =>
        throw new NotImplementedException();
}

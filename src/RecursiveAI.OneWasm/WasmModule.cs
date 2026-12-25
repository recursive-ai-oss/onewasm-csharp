using System.Collections.ObjectModel;
using System.Runtime.CompilerServices;
using RecursiveAI.OneWasm.Binary;
using RecursiveAI.OneWasm.Validation;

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
    private ReadOnlyCollection<WasmImportDescriptor>? _imports;
    private ReadOnlyCollection<WasmExportDescriptor>? _exports;
    private ReadOnlyCollection<WasmCustomSection>? _customSections;

    internal WasmModule(ModuleData data) => Data = data;

    /// <summary>The imports, in module order.</summary>
    public IReadOnlyList<WasmImportDescriptor> Imports => _imports ??=
        Array.AsReadOnly(Array.ConvertAll(Data.Imports, i => new WasmImportDescriptor(i.Module, i.Name, i.Type)));

    /// <summary>The exports, in module order.</summary>
    public IReadOnlyList<WasmExportDescriptor> Exports => _exports ??=
        Array.AsReadOnly(Array.ConvertAll(Data.Exports, e => new WasmExportDescriptor(e.Name, TypeOf(e))));

    /// <summary>The custom sections, in module order.</summary>
    public IReadOnlyList<WasmCustomSection> CustomSections => _customSections ??=
        Array.AsReadOnly(Array.ConvertAll(
            Data.CustomSections,
            c => new WasmCustomSection(c.Name, Data.Bytes.AsMemory(c.Payload.Offset, c.Payload.Length))));

    internal ModuleData Data { get; }

    /// <summary>
    /// Decodes and validates a binary module. The bytes are copied. The functions of a large module are validated
    /// on up to four threads, this one among them; the result and the error are those of one thread.
    /// </summary>
    /// <param name="bytes">The module in the binary format.</param>
    /// <param name="limits">Bounds on the module; <see cref="WasmLimits.Default"/> when null.</param>
    /// <exception cref="WasmCompileException">The module is malformed or invalid.</exception>
    /// <exception cref="WasmLimitException">The module exceeds a limit.</exception>
    public static WasmModule Compile(ReadOnlySpan<byte> bytes, WasmLimits? limits = null)
    {
        limits ??= WasmLimits.Default;
        return Build(Copy(bytes, limits), limits, WasmFeatures.All, default);
    }

    /// <summary>
    /// <see cref="Compile"/> on the thread pool. The bytes are copied before this returns, so the caller may
    /// reuse the buffer at once.
    /// </summary>
    /// <exception cref="WasmCompileException">The module is malformed or invalid.</exception>
    /// <exception cref="WasmLimitException">The module exceeds a limit.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    public static Task<WasmModule> CompileAsync(
        ReadOnlyMemory<byte> bytes, WasmLimits? limits = null, CancellationToken cancellationToken = default)
    {
        WasmLimits bounds = limits ?? WasmLimits.Default;
        byte[] copy;
        try
        {
            copy = Copy(bytes.Span, bounds);
        }
        catch (WasmLimitException error)
        {
            return Task.FromException<WasmModule>(error);
        }

        return Task.Run(() => Build(copy, bounds, WasmFeatures.All, cancellationToken), cancellationToken);
    }

    /// <summary>
    /// Compiles a module while it is being read from <paramref name="stream"/>, to its end; see
    /// <see cref="WasmStreamingCompiler"/>. The result and the errors are those of <see cref="Compile"/>. The
    /// stream is not closed, and nothing more is read from it once the module is larger than
    /// <see cref="WasmLimits.MaxModuleSize"/>.
    /// </summary>
    /// <param name="stream">The module in the binary format.</param>
    /// <param name="limits">Bounds on the module; <see cref="WasmLimits.Default"/> when null.</param>
    /// <param name="cancellationToken">Stops the reading and the compiling.</param>
    /// <exception cref="ArgumentNullException"><paramref name="stream"/> is null.</exception>
    /// <exception cref="WasmCompileException">The module is malformed or invalid.</exception>
    /// <exception cref="WasmLimitException">The module exceeds a limit.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    /// <remarks>What the stream throws comes through unchanged.</remarks>
    public static Task<WasmModule> CompileAsync(
        Stream stream, WasmLimits? limits = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        return CompileAsync(Pieces(stream, cancellationToken), limits, cancellationToken);
    }

    /// <summary>
    /// <see cref="CompileAsync(Stream, WasmLimits?, CancellationToken)"/> for a module that arrives in pieces of
    /// any size. A piece is copied before the next one is asked for, so the source may reuse its buffer.
    /// </summary>
    /// <param name="pieces">The module in the binary format, in order.</param>
    /// <param name="limits">Bounds on the module; <see cref="WasmLimits.Default"/> when null.</param>
    /// <param name="cancellationToken">Stops the compiling, and is given to the source.</param>
    /// <exception cref="ArgumentNullException"><paramref name="pieces"/> is null.</exception>
    /// <exception cref="WasmCompileException">The module is malformed or invalid.</exception>
    /// <exception cref="WasmLimitException">The module exceeds a limit.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    /// <remarks>What the source throws comes through unchanged.</remarks>
    public static Task<WasmModule> CompileAsync(
        IAsyncEnumerable<ReadOnlyMemory<byte>> pieces,
        WasmLimits? limits = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pieces);
        return Read(pieces, new WasmStreamingCompiler(limits, cancellationToken), cancellationToken);

        static async Task<WasmModule> Read(
            IAsyncEnumerable<ReadOnlyMemory<byte>> pieces, WasmStreamingCompiler compiler, CancellationToken cancellationToken)
        {
            try
            {
                await foreach (ReadOnlyMemory<byte> piece in pieces.WithCancellation(cancellationToken).ConfigureAwait(false))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!compiler.Append(piece.Span))
                    {
                        break;
                    }
                }
            }
            catch
            {
                compiler.Cancel();
                throw;
            }

            return await compiler.FinishAsync().ConfigureAwait(false);
        }
    }

    private static async IAsyncEnumerable<ReadOnlyMemory<byte>> Pieces(
        Stream stream, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[64 << 10];
        int read;
        while ((read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            yield return buffer.AsMemory(0, read);
        }
    }

    /// <summary>Whether <see cref="Compile"/> would succeed.</summary>
    public static bool Validate(ReadOnlySpan<byte> bytes, WasmLimits? limits = null) =>
        Validate(bytes, limits, WasmFeatures.All);

    internal static bool Validate(ReadOnlySpan<byte> bytes, WasmLimits? limits, WasmFeatures features)
    {
        try
        {
            limits ??= WasmLimits.Default;
            Build(Copy(bytes, limits), limits, features, default);
            return true;
        }
        catch (WasmException error) when (error is WasmCompileException or WasmLimitException)
        {
            return false;
        }
    }

    /// <summary><see cref="Compile"/> for bytes nothing else holds: the module keeps the array itself.</summary>
    /// <remarks>
    /// <paramref name="poll"/> is called every so often while function bodies are validated and may throw to stop;
    /// with <paramref name="onThisThread"/> the calls come at the same places for the same bytes.
    /// </remarks>
    internal static WasmModule CompileOwned(
        byte[] bytes, WasmLimits limits, WasmFeatures features, Action? poll = null, bool onThisThread = false,
        CancellationToken cancellationToken = default) =>
        bytes.Length > limits.MaxModuleSize
            ? Compile(bytes, limits)
            : Build(bytes, limits, features, cancellationToken, poll, onThisThread);

    private static byte[] Copy(ReadOnlySpan<byte> bytes, WasmLimits limits)
    {
        if (bytes.Length > limits.MaxModuleSize)
        {
            throw new WasmLimitException(WasmLimitKind.ModuleSize, $"The module is larger than {limits.MaxModuleSize} bytes.");
        }

        try
        {
            return bytes.ToArray();
        }
        catch (OutOfMemoryException)
        {
            throw OutOfMemory();
        }
    }

    internal static WasmLimitException OutOfMemory() => new(WasmLimitKind.Memory, "Not enough memory to compile the module.");

    internal static WasmModule Build(
        byte[] bytes, WasmLimits limits, WasmFeatures features, CancellationToken cancellationToken,
        Action? poll = null, bool onThisThread = false)
    {
        try
        {
            ModuleData data = ModuleParser.Parse(bytes, limits, features, cancellationToken);
            ModuleValidator.Validate(data, cancellationToken, poll, onThisThread);
            return new WasmModule(data);
        }
        catch (OutOfMemoryException)
        {
            throw OutOfMemory();
        }
    }

    private WasmExternType TypeOf(ExportEntry export) => export.Kind switch
    {
        WasmExternalKind.Function => Data.Types[Data.FunctionTypes[export.Index]].Function!,
        WasmExternalKind.Table => Data.Tables[export.Index],
        WasmExternalKind.Memory => Data.Memories[export.Index],
        WasmExternalKind.Tag => Data.TagType(Data.Tags[export.Index]),
        _ => Data.Globals[export.Index].Type,
    };
}

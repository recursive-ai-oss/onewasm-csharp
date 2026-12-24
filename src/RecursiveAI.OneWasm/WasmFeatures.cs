namespace RecursiveAI.OneWasm;

/// <summary>
/// The parts of the language a compile can leave out: a module that uses one then fails as malformed or
/// invalid. Scripts find out what is supported by validating a small module, so the JavaScript package leaves
/// out what it cannot yet offer to them. Compiling through the public API accepts everything.
/// </summary>
[Flags]
internal enum WasmFeatures
{
    None = 0,

    /// <summary>Shared memories and atomic instructions (threads proposal).</summary>
    Threads = 1,

    /// <summary>Typed references and collected objects.</summary>
    Gc = 2,

    All = Threads | Gc,
}

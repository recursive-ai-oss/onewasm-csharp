namespace RecursiveAI.OneWasm;

/// <summary>
/// Base of the errors the engine reports. Exceptions thrown by host functions are not wrapped: they pass
/// through calls unchanged.
/// </summary>
public class WasmException : Exception
{
    /// <summary>Makes an error.</summary>
    public WasmException()
    {
    }

    /// <summary>Makes an error with a message.</summary>
    public WasmException(string message)
        : base(message)
    {
    }

    /// <summary>Makes an error with a message and a cause.</summary>
    public WasmException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>A module is malformed or invalid.</summary>
public sealed class WasmCompileException : WasmException
{
    /// <summary>Makes an error.</summary>
    public WasmCompileException()
    {
    }

    /// <summary>Makes an error with a message.</summary>
    public WasmCompileException(string message)
        : base(message)
    {
    }

    /// <summary>Makes an error with a message and a cause.</summary>
    public WasmCompileException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>Makes an error at a position in the input.</summary>
    public WasmCompileException(string message, long offset)
        : base(message) => Offset = offset;

    /// <summary>
    /// Where the error was found: a byte offset in a binary module, or a character offset in the text format.
    /// -1 when unknown.
    /// </summary>
    public long Offset { get; } = -1;
}

/// <summary>A module's imports could not be satisfied.</summary>
public sealed class WasmLinkException : WasmException
{
    /// <summary>Makes an error.</summary>
    public WasmLinkException()
    {
    }

    /// <summary>Makes an error with a message.</summary>
    public WasmLinkException(string message)
        : base(message)
    {
    }

    /// <summary>Makes an error with a message and a cause.</summary>
    public WasmLinkException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>Why execution trapped.</summary>
public enum WasmTrapKind
{
    /// <summary>No particular reason was given.</summary>
    Unspecified,

    /// <summary>An <c>unreachable</c> instruction ran.</summary>
    Unreachable,

    /// <summary>A memory access or data segment was out of bounds.</summary>
    MemoryOutOfBounds,

    /// <summary>A table access or element segment was out of bounds.</summary>
    TableOutOfBounds,

    /// <summary><c>call_indirect</c> used an index past the end of the table.</summary>
    UndefinedElement,

    /// <summary><c>call_indirect</c> found a null element.</summary>
    UninitializedElement,

    /// <summary><c>call_indirect</c> found a function of another type.</summary>
    IndirectCallTypeMismatch,

    /// <summary>Integer division or remainder by zero.</summary>
    IntegerDivideByZero,

    /// <summary>An integer division or conversion result did not fit.</summary>
    IntegerOverflow,

    /// <summary>A NaN was converted to an integer.</summary>
    InvalidConversionToInteger,

    /// <summary>A null reference where an object or an exception is needed.</summary>
    NullReference,

    /// <summary>A <c>ref.cast</c> to a type the value does not have.</summary>
    CastFailure,

    /// <summary>An array index or range past its end.</summary>
    ArrayOutOfBounds,

    /// <summary>An atomic access at an address that is not a multiple of its size.</summary>
    UnalignedAtomic,

    /// <summary>A wait on a memory that is not shared.</summary>
    ExpectedSharedMemory,

    /// <summary>A wait where <see cref="WasmStore.CanWait"/> is false.</summary>
    WaitNotAllowed,
}

/// <summary>Execution trapped, as the specification requires.</summary>
public sealed class WasmTrapException : WasmException
{
    /// <summary>Makes a trap.</summary>
    public WasmTrapException()
    {
    }

    /// <summary>Makes a trap with a message.</summary>
    public WasmTrapException(string message)
        : base(message)
    {
    }

    /// <summary>Makes a trap with a message and a cause.</summary>
    public WasmTrapException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>Makes a trap of a kind.</summary>
    public WasmTrapException(WasmTrapKind kind, string message)
        : base(message) => Kind = kind;

    /// <summary>Why execution trapped.</summary>
    public WasmTrapKind Kind { get; }
}

/// <summary>Which limit stopped the engine.</summary>
public enum WasmLimitKind
{
    /// <summary>No particular limit was given.</summary>
    Unspecified,

    /// <summary><see cref="WasmLimits.MaxModuleSize"/>.</summary>
    ModuleSize,

    /// <summary><see cref="WasmLimits.MaxFunctions"/>.</summary>
    Functions,

    /// <summary><see cref="WasmLimits.MaxLocals"/>.</summary>
    Locals,

    /// <summary><see cref="WasmLimits.MaxParameters"/>.</summary>
    Parameters,

    /// <summary><see cref="WasmLimits.MaxNestingDepth"/>.</summary>
    Nesting,

    /// <summary><see cref="WasmLimits.MaxCallDepth"/> or <see cref="WasmLimits.MaxStackSlots"/>: the call stack is exhausted.</summary>
    CallDepth,

    /// <summary><see cref="WasmLimits.MaxStoreBytes"/>, or .NET could not allocate.</summary>
    Memory,

    /// <summary><see cref="WasmLimits.MaxTableElements"/>.</summary>
    TableSize,

    /// <summary>The work budget ran out.</summary>
    Work,

    /// <summary><see cref="WasmLimits.MaxExecutionTime"/> passed.</summary>
    Time,

    /// <summary><see cref="WasmStore.Terminate"/> was called.</summary>
    Terminated,

    /// <summary>The types a module defines.</summary>
    Types,

    /// <summary>
    /// A module declares more imports, exports, globals, tags, tables or segments than allowed, or has a function
    /// body that is too long.
    /// </summary>
    Definitions,
}

/// <summary>A limit stopped compiling or running.</summary>
public sealed class WasmLimitException : WasmException
{
    /// <summary>Makes an error.</summary>
    public WasmLimitException()
    {
    }

    /// <summary>Makes an error with a message.</summary>
    public WasmLimitException(string message)
        : base(message)
    {
    }

    /// <summary>Makes an error with a message and a cause.</summary>
    public WasmLimitException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>Makes an error for a limit.</summary>
    public WasmLimitException(WasmLimitKind kind, string message)
        : base(message) => Kind = kind;

    /// <summary>Which limit was reached.</summary>
    public WasmLimitKind Kind { get; }
}

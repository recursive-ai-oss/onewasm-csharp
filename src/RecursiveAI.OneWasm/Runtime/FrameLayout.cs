namespace RecursiveAI.OneWasm.Runtime;

/// <summary>
/// How a call's frame lies in the store's value stack. This is the whole contract between the interpreter and
/// compiled code.
/// <list type="bullet">
/// <item>The stack is a <c>ulong[]</c> of slots with a parallel <c>object?[]</c> for references at the same
/// indexes. A frame is a window of it; offsets below are from the frame's first slot.</item>
/// <item>Parameters come first, from offset 0, then the other locals (zero or null on entry), then the
/// operands, packed in stack order. A value takes <see cref="Width(WasmValueType)"/> slots.</item>
/// <item><c>i32</c> and <c>f32</c> bits are the low half of their slot; the high half is undefined, so readers
/// truncate. A <c>v128</c> is its low 64 bits, then its high 64 bits.</item>
/// <item>A <c>funcref</c> is a <see cref="WasmFunction"/> or null and an <c>externref</c> any object or null,
/// in the reference array; the number slot is then undefined.</item>
/// <item>A call's frame begins at the caller's first argument slot, so arguments are the callee's parameters
/// without copying. On return the results are packed from offset 0.</item>
/// <item>At calls and loop headers every live value is in its slot.</item>
/// <item>Any call, to the host or not, may grow a memory, which replaces its array: reload
/// <see cref="WasmMemory.Buffer"/> after every call. (<see cref="WasmStore.Checkpoint"/> may not change the
/// store, so it needs no reload.)</item>
/// </list>
/// </summary>
internal static class FrameLayout
{
    /// <summary>Slots a value of this type takes.</summary>
    public static int Width(WasmValueType type) => type == WasmValueType.V128 ? 2 : 1;

    /// <summary>Slots a sequence of values takes.</summary>
    public static int Width(ReadOnlySpan<WasmValueType> types)
    {
        int width = 0;
        foreach (WasmValueType type in types)
        {
            width += Width(type);
        }

        return width;
    }
}

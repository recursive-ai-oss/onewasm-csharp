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
/// <item>At calls, throws and loop headers every live value is in its slot.</item>
/// <item>A tail call (<c>return_call</c>) moves the arguments to offset 0 and reuses the frame.</item>
/// <item>At a throw (<c>throw</c>, <c>throw_ref</c>, <c>rethrow</c>, or a call that raises) the values of a
/// <c>throw</c> are at its argument slots and the <c>exnref</c> of <c>throw_ref</c> in its slot of the reference
/// array. The frame stays as it is until a handler is found.</item>
/// <item>At a catch the frame is the handler's own, cut back to the handler's block: locals and the operands below
/// the block hold what they held, the tag's values (none for <c>catch_all</c>) lie from the target's base slot,
/// then the <see cref="WasmThrownException"/> itself in the reference array if the clause asks for an
/// <c>exnref</c>. A <c>try_table</c> clause writes there and branches; one that returns writes from offset 0.</item>
/// <item>What a <c>rethrow</c> will need is not in the frame. A handler that has one puts the exception on the
/// store's caught stack under the frame's call depth and the handler's block depth. Compiled code may keep its
/// own, but code handing a frame over inside such a handler must put it there. Compiled code calling into the
/// interpreter, or interpreted code into compiled, passes exceptions as <see cref="WasmThrownException"/>.</item>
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

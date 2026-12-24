namespace RecursiveAI.OneWasm.Types;

/// <summary>
/// What a <see cref="WasmValueType"/> refers to: there is one per number type, per abstract heap type and
/// nullability, and per definition and nullability.
/// </summary>
internal sealed class TypeForm(byte code, bool nonNull, TypeDefinition? definition)
{
    // From the bottom heap type of validation to i32, each nullable and not.
    private const int First = 0x68;

    private static readonly TypeForm[] Plain =
        [.. Enumerable.Range(0, (0x80 - First) * 2).Select(i => new TypeForm((byte)(First + (i >> 1)), (i & 1) != 0, null))];

    public readonly byte Code = code;

    public readonly bool NonNull = nonNull;

    public readonly TypeDefinition? Definition = definition;

    public static TypeForm Abstract(byte code, bool nonNull) => Plain[((code - First) * 2) + (nonNull ? 1 : 0)];
}

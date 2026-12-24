namespace RecursiveAI.OneWasm.Tests.Validation;

/// <summary>Puts small binary modules together for the tests.</summary>
internal static class Wasm
{
    public const byte I32 = 0x7F;
    public const byte I64 = 0x7E;

    public static byte[] Module(params byte[][] sections) =>
        [0, (byte)'a', (byte)'s', (byte)'m', 1, 0, 0, 0, .. sections.SelectMany(s => s)];

    public static byte[] Section(byte id, params byte[] content) => [id, .. Leb((uint)content.Length), .. content];

    public static byte[] Leb(uint value)
    {
        var bytes = new List<byte>();
        for (; value >= 0x80; value >>= 7)
        {
            bytes.Add((byte)(value | 0x80));
        }

        bytes.Add((byte)value);
        return [.. bytes];
    }

    /// <summary>One function of type <paramref name="parameters"/> to <paramref name="results"/>, with a memory.</summary>
    /// <param name="parameters">Value type bytes.</param>
    /// <param name="results">Value type bytes.</param>
    /// <param name="code">The instructions, without the local declarations and the final <c>end</c>.</param>
    public static byte[] Function(byte[] parameters, byte[] results, params byte[] code) =>
        WithBody(parameters, results, [0, .. code, 0x0B]);

    /// <summary><see cref="Function"/> with the whole code entry: local declarations and expression.</summary>
    public static byte[] WithBody(byte[] parameters, byte[] results, byte[] body) => Module(
        Section(1, [1, 0x60, (byte)parameters.Length, .. parameters, (byte)results.Length, .. results]),
        Section(3, 1, 0),
        Section(5, 1, 0, 1),
        Section(10, [1, .. Leb((uint)body.Length), .. body]));
}

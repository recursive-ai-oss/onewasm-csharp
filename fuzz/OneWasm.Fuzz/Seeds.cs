namespace RecursiveAI.OneWasm.Fuzz;

/// <summary>Valid modules to mutate, which between them use every section and most instructions.</summary>
internal static class Seeds
{
    private const byte I32 = 0x7F;
    private const byte I64 = 0x7E;
    private const byte F32 = 0x7D;
    private const byte F64 = 0x7C;
    private const byte FuncRef = 0x70;
    private const byte ExternRef = 0x6F;

    public static byte[][] All() => [Everything(), Numbers(), Exceptions()];

    private static byte[] Everything()
    {
        byte[] code =
        [
            // Blocks of every kind of type, with each branch.
            0x02, 0x40, 0x03, 0x40, 0x20, 0, 0x0D, 1, 0x20, 0, 0x0E, 2, 0, 1, 1, 0x0B, 0x0B,
            0x41, 1, 0x41, 2, 0x02, 2, 0x6A, 0x41, 0, 0x0D, 0, 0x0B, 0x1A,
            0x20, 0, 0x04, I32, 0x41, 1, 0x05, 0x41, 2, 0x0B, 0x1A,
            0x02, I32, 0x41, 3, 0x0C, 0, 0x00, 0x6A, 0x02, 0x40, 0x0B, 0x0B, 0x1A,
            // Locals, globals, calls, select.
            0x20, 1, 0x21, 1, 0x20, 1, 0x22, 1, 0x1A, 0x23, 0, 0x1A, 0x41, 5, 0x24, 1,
            0x10, 0, 0x41, 1, 0x41, 0, 0x11, 1, 0, 0x1A,
            0x41, 1, 0x41, 2, 0x20, 0, 0x1B, 0x1A, 0xD0, FuncRef, 0xD0, FuncRef, 0x20, 0, 0x1C, 1, FuncRef, 0xD1, 0x1A,
            0xD2, 1, 0x1A,
            // Memory and tables.
            0x41, 0, 0x28, 2, 4, 0x1A, 0x41, 0, 0x29, 3, 0x80, 0x80, 0x04, 0x1A, 0x41, 0, 0x41, 1, 0x3A, 0, 0,
            0x41, 0, 0x43, 0, 0, 0xC0, 0x7F, 0x38, 2, 0, 0x3F, 0, 0x40, 0, 0x1A,
            0x41, 0, 0x41, 0, 0x41, 0, 0xFC, 8, 1, 0, 0xFC, 9, 1,
            0x41, 0, 0x41, 0, 0x41, 0, 0xFC, 10, 0, 0, 0x41, 0, 0x41, 0, 0x41, 0, 0xFC, 11, 0,
            0x41, 0, 0x41, 0, 0x41, 0, 0xFC, 12, 1, 0, 0xFC, 13, 1, 0x41, 0, 0x41, 0, 0x41, 0, 0xFC, 14, 0, 0,
            0x41, 0, 0x25, 0, 0x1A, 0x41, 0, 0xD0, FuncRef, 0x26, 0,
            0xD0, ExternRef, 0x41, 1, 0xFC, 15, 1, 0x1A, 0xFC, 16, 1, 0x1A, 0x41, 0, 0xD0, ExternRef, 0x41, 0, 0xFC, 17, 1,
            0x0F,
            0x0B,
        ];
        byte[] body = [2, 1, I64, 3, F32, .. code];
        return Module(
            Section(0, 4, (byte)'n', (byte)'a', (byte)'m', (byte)'e', 1, 2, 3),
            Section(1, 3, 0x60, 1, I32, 0, 0x60, 0, 1, I32, 0x60, 2, I32, I32, 1, I32),
            Section(2, 2, 1, (byte)'m', 1, (byte)'f', 0, 1, 1, (byte)'m', 1, (byte)'g', 3, I32, 0),
            Section(3, 1, 0),
            Section(4, 2, FuncRef, 1, 1, 8, ExternRef, 0, 0),
            Section(5, 1, 1, 1, 2),
            Section(6, 2, I32, 1, 0x23, 0, 0x0B, FuncRef, 0, 0xD2, 1, 0x0B),
            Section(7, 2, 1, (byte)'f', 0, 1, 1, (byte)'m', 2, 0),
            Section(
                9, 8,
                0, 0x41, 0, 0x0B, 1, 1,
                1, 0, 1, 0,
                2, 0, 0x41, 0, 0x0B, 0, 1, 1,
                3, 0, 1, 1,
                4, 0x41, 0, 0x0B, 1, 0xD2, 0, 0x0B,
                5, FuncRef, 1, 0xD0, FuncRef, 0x0B,
                6, 0, 0x41, 0, 0x0B, FuncRef, 1, 0xD2, 1, 0x0B,
                7, FuncRef, 1, 0xD2, 0, 0x0B),
            Section(12, 3),
            Section(10, [1, .. Leb(body.Length), .. body]),
            Section(11, 3, 0, 0x41, 0, 0x0B, 1, 7, 1, 2, 7, 8, 2, 0, 0x41, 1, 0x0B, 0));
    }

    // Both forms of exception handling and both tail calls.
    private static byte[] Exceptions()
    {
        byte[] code =
        [
            0,
            0x02, 0x40, 0x02, I32, 0x02, 0x69,
            0x1F, 0x40, 3, 0, 1, 1, 2, 2, 3, 0, 0x41, 5, 0x08, 1, 0x0B,
            0x00, 0x0B, 0x0A, 0x0B, 0x1A, 0x0B,
            0x06, I32, 0x06, 0x40, 0x08, 0, 0x18, 0, 0x41, 1,
            0x07, 1, 0x06, 0x40, 0x08, 0, 0x19, 0x09, 1, 0x0B,
            0x19, 0x41, 2, 0x0B, 0x1A,
            0x12, 1,
            0x0B,
        ];
        byte[] callee = [0, 0x41, 0, 0x13, 0, 0, 0x0B];
        return Module(
            Section(1, 3, 0x60, 0, 1, I32, 0x60, 1, I32, 0, 0x60, 0, 0),
            Section(3, 2, 0, 0),
            Section(4, 1, FuncRef, 0, 1),
            Section(13, 2, 0, 2, 0, 1),
            Section(7, 1, 1, (byte)'t', 4, 0),
            Section(9, 1, 0, 0x41, 0, 0x0B, 1, 0),
            Section(10, [2, .. Leb(code.Length), .. code, .. Leb(callee.Length), .. callee]));
    }

    private static byte[] Numbers()
    {
        // Each instruction gets constants of its operand type and has its result dropped.
        var code = new List<byte> { 0 };
        void Add(int first, int last, byte operand, int operands)
        {
            for (int opcode = first; opcode <= last; opcode++)
            {
                for (int i = 0; i < operands; i++)
                {
                    code.AddRange(operand switch
                    {
                        I32 => [0x41, 0x7F],
                        I64 => [0x42, 0x80, 0x7F],
                        F32 => [0x43, 0, 0, 0x80, 0x3F],
                        _ => (byte[])[0x44, 0, 0, 0, 0, 0, 0, 0xF0, 0x3F],
                    });
                }

                code.AddRange(opcode > 0xFF ? [0xFC, (byte)opcode] : [(byte)opcode]);
                code.Add(0x1A);
            }
        }

        Add(0x45, 0x45, I32, 1);
        Add(0x46, 0x4F, I32, 2);
        Add(0x50, 0x50, I64, 1);
        Add(0x51, 0x5A, I64, 2);
        Add(0x5B, 0x60, F32, 2);
        Add(0x61, 0x66, F64, 2);
        Add(0x67, 0x69, I32, 1);
        Add(0x6A, 0x78, I32, 2);
        Add(0x79, 0x7B, I64, 1);
        Add(0x7C, 0x8A, I64, 2);
        Add(0x8B, 0x91, F32, 1);
        Add(0x92, 0x98, F32, 2);
        Add(0x99, 0x9F, F64, 1);
        Add(0xA0, 0xA6, F64, 2);
        Add(0xC0, 0xC1, I32, 1);
        Add(0xC2, 0xC4, I64, 1);
        Add(0x100, 0x101, F32, 1);
        Add(0x102, 0x103, F64, 1);
        Add(0x104, 0x105, F32, 1);
        Add(0x106, 0x107, F64, 1);
        code.Add(0x0B);
        return Module(
            Section(1, 1, 0x60, 0, 0),
            Section(3, 1, 0),
            Section(10, [1, .. Leb(code.Count), .. code]));
    }

    private static byte[] Module(params byte[][] sections) =>
        [0, (byte)'a', (byte)'s', (byte)'m', 1, 0, 0, 0, .. sections.SelectMany(s => s)];

    private static byte[] Section(byte id, params byte[] content) => [id, .. Leb(content.Length), .. content];

    private static byte[] Leb(int value)
    {
        var bytes = new List<byte>();
        for (; value >= 0x80; value >>= 7)
        {
            bytes.Add((byte)(value | 0x80));
        }

        bytes.Add((byte)value);
        return [.. bytes];
    }
}

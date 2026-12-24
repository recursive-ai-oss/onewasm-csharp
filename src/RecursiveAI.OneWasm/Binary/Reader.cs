using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Unicode;

namespace RecursiveAI.OneWasm.Binary;

/// <summary>
/// Reads the binary format (specification chapter "Binary Format") from part of the module's bytes. Every
/// read is bounded by <see cref="End"/>. Messages use the wording of the official test suite.
/// </summary>
internal struct Reader(byte[] bytes, int position, int end)
{
    // Compiled fully at the first call. Loading is often all a process does with this code, and under tiered
    // compilation its first, instrumented form is several times slower; threads validating at once make it slower
    // still, by writing the same counters.
    private const MethodImplOptions Optimized = MethodImplOptions.AggressiveOptimization;

    private const string Truncated = "unexpected end of section or function";

    public readonly byte[] Bytes = bytes;
    public int Position = position;
    public int End = end;

    public readonly int Remaining => End - Position;

    public readonly bool AtEnd => Position >= End;

    public static WasmCompileException Error(string message, int offset) => new($"{message} (at byte {offset})", offset);

    public readonly WasmCompileException Error(string message) => Error(message, Position);

    public readonly byte Peek() => Position < End ? Bytes[Position] : throw Error(Truncated);

    public byte Byte() => Position < End ? Bytes[Position++] : throw Error(Truncated);

    /// <summary>Takes the next <paramref name="length"/> bytes.</summary>
    [MethodImpl(Optimized)]
    public ByteRange Range(uint length)
    {
        if (length > (uint)Remaining)
        {
            throw Error("length out of bounds");
        }

        var range = new ByteRange(Position, (int)length);
        Position += (int)length;
        return range;
    }

    [MethodImpl(Optimized)]
    public uint U32()
    {
        // The usual case is one byte.
        if (Position < End && Bytes[Position] < 0x80)
        {
            return Bytes[Position++];
        }

        return (uint)Unsigned(32);
    }

    [MethodImpl(Optimized)]
    public int S32()
    {
        if (Position < End && Bytes[Position] < 0x80)
        {
            return (Bytes[Position++] << 25) >> 25;
        }

        return (int)Signed(32);
    }

    [MethodImpl(Optimized)]
    public long S33() => Signed(33);

    [MethodImpl(Optimized)]
    public long S64() => Signed(64);

    [MethodImpl(Optimized)]
    public uint Fixed32()
    {
        ByteRange range = Range(4);
        return BinaryPrimitives.ReadUInt32LittleEndian(Bytes.AsSpan(range.Offset));
    }

    [MethodImpl(Optimized)]
    public ulong Fixed64()
    {
        ByteRange range = Range(8);
        return BinaryPrimitives.ReadUInt64LittleEndian(Bytes.AsSpan(range.Offset));
    }

    /// <summary>
    /// A vector's length. Each element takes at least <paramref name="minimumSize"/> bytes, so a count the rest
    /// of the input cannot hold is refused before anything is allocated for it.
    /// </summary>
    [MethodImpl(Optimized)]
    public int Count(int minimumSize = 1)
    {
        uint count = U32();
        if (count > (uint)(Remaining / minimumSize))
        {
            throw Error(Truncated);
        }

        return (int)count;
    }

    [MethodImpl(Optimized)]
    public string Name()
    {
        ByteRange range = Range(U32());
        ReadOnlySpan<byte> utf8 = Bytes.AsSpan(range.Offset, range.Length);
        return Utf8.IsValid(utf8) ? Encoding.UTF8.GetString(utf8) : throw Error("malformed UTF-8 encoding", range.Offset);
    }

    [MethodImpl(Optimized)]
    public WasmValueType ValueType()
    {
        byte code = Byte();
        return code switch
        {
            0x7F or 0x7E or 0x7D or 0x7C or 0x7B or 0x70 or 0x6F or 0x69 => new WasmValueType(code),
            _ => throw Error("malformed value type", Position - 1),
        };
    }

    [MethodImpl(Optimized)]
    public WasmValueType ReferenceType()
    {
        byte code = Byte();
        return code is 0x70 or 0x6F or 0x69 ? new WasmValueType(code) : throw Error("malformed reference type", Position - 1);
    }

    // LEB128 may use padding bytes, but no more than the width needs, and the bits past the width must be
    // zero (unsigned) or copies of the sign bit (signed).
    [MethodImpl(Optimized)]
    private ulong Unsigned(int bits)
    {
        ulong result = 0;
        for (int shift = 0; ; shift += 7)
        {
            byte b = Byte();
            if (shift + 7 >= bits)
            {
                if ((b & 0x80) != 0)
                {
                    throw Error("integer representation too long", Position - 1);
                }

                if (b >> (bits - shift) != 0)
                {
                    throw Error("integer too large", Position - 1);
                }
            }

            result |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
            {
                return result;
            }
        }
    }

    [MethodImpl(Optimized)]
    private long Signed(int bits)
    {
        long result = 0;
        for (int shift = 0; ; shift += 7)
        {
            byte b = Byte();
            if (shift + 7 >= bits)
            {
                if ((b & 0x80) != 0)
                {
                    throw Error("integer representation too long", Position - 1);
                }

                // The sign bit and everything above it within the seven payload bits must agree.
                int top = (b & 0x7F) >> (bits - shift - 1);
                if (top != 0 && top != 0x7F >> (bits - shift - 1))
                {
                    throw Error("integer too large", Position - 1);
                }
            }

            result |= (long)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
            {
                int used = shift + 7;
                return used >= 64 ? result : (result << (64 - used)) >> (64 - used);
            }
        }
    }
}

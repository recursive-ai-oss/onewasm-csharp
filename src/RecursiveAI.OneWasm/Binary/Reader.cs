using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Unicode;
using RecursiveAI.OneWasm.Types;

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

    /// <summary>What the types read may use.</summary>
    public WasmFeatures Features = WasmFeatures.All;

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
    public ulong U64()
    {
        if (Position < End && Bytes[Position] < 0x80)
        {
            return Bytes[Position++];
        }

        return Unsigned(64);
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

    /// <summary>A value type, whose defined heap types are indexes into <paramref name="types"/>.</summary>
    [MethodImpl(Optimized)]
    public WasmValueType ValueType(ReadOnlySpan<TypeDefinition> types)
    {
        RawValue raw = RawValueType(types.Length);
        return raw.Index < 0 ? raw.Type : new WasmValueType(types[raw.Index], !raw.Type.IsNullable);
    }

    [MethodImpl(Optimized)]
    public WasmValueType ReferenceType(ReadOnlySpan<TypeDefinition> types)
    {
        int at = Position;
        WasmValueType type = ValueType(types);
        return type.IsReference ? type : throw Error("malformed reference type", at);
    }

    /// <summary>A value type that may name one of <paramref name="typeCount"/> types not yet made.</summary>
    public RawValue RawValueType(int typeCount)
    {
        byte code = Byte();
        // Without collected objects, the reference types are funcref, externref and exnref.
        bool collected = (Features & WasmFeatures.Gc) != 0;
        if (code is >= 0x7B and <= 0x7F or 0x69 or 0x6F or 0x70 || (collected && code is >= 0x69 and <= 0x74))
        {
            return new RawValue(new WasmValueType(code), -1);
        }

        if (!collected || code is not (0x63 or 0x64))
        {
            throw Error("malformed value type", Position - 1);
        }

        (byte heap, int index) = HeapType(typeCount);
        return new RawValue(new WasmValueType(heap, code == 0x64), index);
    }

    /// <summary>A heap type: an abstract one with index -1, or a type index with a placeholder code.</summary>
    public (byte Code, int Index) HeapType(int typeCount)
    {
        int at = Position;
        long heap = S33();
        bool collected = (Features & WasmFeatures.Gc) != 0;
        if (!collected && heap + 0x80 is not (0x69 or 0x6F or 0x70))
        {
            throw Error("malformed heap type", at);
        }

        if (heap >= 0)
        {
            return heap < typeCount ? ((byte)0x6E, (int)heap) : throw Error("unknown type", at);
        }

        long code = heap + 0x80;
        return code is >= 0x69 and <= 0x74 ? ((byte)code, -1) : throw Error("malformed heap type", at);
    }

    /// <summary>The nullable or non-null reference to a heap type.</summary>
    public WasmValueType Reference(ReadOnlySpan<TypeDefinition> types, bool nonNull)
    {
        (byte code, int index) = HeapType(types.Length);
        return index < 0 ? new WasmValueType(code, nonNull) : new WasmValueType(types[index], nonNull);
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

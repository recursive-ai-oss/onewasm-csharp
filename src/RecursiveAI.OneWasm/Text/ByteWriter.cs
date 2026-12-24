namespace RecursiveAI.OneWasm.Text;

/// <summary>A growing buffer with the integer forms of the binary format.</summary>
internal sealed class ByteWriter
{
    private byte[] _buffer = [];

    public int Length { get; private set; }

    public ReadOnlySpan<byte> Span => _buffer.AsSpan(0, Length);

    public void Clear() => Length = 0;

    public void Byte(int value)
    {
        Reserve(1);
        _buffer[Length++] = (byte)value;
    }

    public void Bytes(ReadOnlySpan<byte> value)
    {
        Reserve(value.Length);
        value.CopyTo(_buffer.AsSpan(Length));
        Length += value.Length;
    }

    /// <summary>Unsigned LEB128.</summary>
    public void Unsigned(ulong value)
    {
        for (; value >= 0x80; value >>= 7)
        {
            Byte((byte)value | 0x80);
        }

        Byte((byte)value);
    }

    /// <summary>Signed LEB128.</summary>
    public void Signed(long value)
    {
        while (value is < -64 or > 63)
        {
            Byte((byte)value | 0x80);
            value >>= 7;
        }

        Byte((byte)value & 0x7F);
    }

    /// <summary>A length, then the bytes.</summary>
    public void Prefixed(ReadOnlySpan<byte> value)
    {
        Unsigned((uint)value.Length);
        Bytes(value);
    }

    private void Reserve(int count)
    {
        if (_buffer.Length - Length < count)
        {
            // Past the largest array, the allocation fails and ToBinary reports the limit.
            int size = (int)Math.Min(Math.Max((long)Length + count, Math.Max(16L, _buffer.Length * 2L)), int.MaxValue);
            Array.Resize(ref _buffer, size);
        }
    }
}

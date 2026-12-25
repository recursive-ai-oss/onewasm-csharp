using RecursiveAI.OneWasm.Validation;

namespace RecursiveAI.OneWasm.Binary;

/// <summary>
/// Reads a module's sections as far as the bytes so far allow, handing out each function body as soon as it is
/// whole. It only has to succeed where <see cref="ModuleParser"/> would: after any error the whole bytes are
/// compiled again, in one piece, and that reports it. So a module that is not yet known to be bad simply waits.
/// </summary>
internal sealed class StreamingParser(
    WasmLimits limits, WasmFeatures features, Action? poll = null, CancellationToken stop = default)
{
    private const byte CodeSection = 10;

    private ModuleParser.Sections? _sections;
    private int _position;

    // Inside the code section: where it ends, its bodies, and how many of them have been read.
    private int _codeEnd = -1;
    private ByteRange[]? _bodies;
    private int _body;

    /// <summary>The module so far; null before its header. Its sections before the code are complete once a body is.</summary>
    public ModuleData? Module => _sections?.Module;

    /// <summary>
    /// How many bytes must have arrived before going on is worth a worker's time: to the end of the section or
    /// body it is waiting for, and inside the code section a chunk of bodies, so that a thread is not woken for
    /// every piece off the network.
    /// </summary>
    public int Needed { get; private set; } = 8;

    /// <summary>The code section's declared size, known before any of it has arrived.</summary>
    public int CodeSize { get; private set; }

    /// <summary>
    /// Goes on reading <paramref name="bytes"/>, of which the first <paramref name="length"/> have arrived, and
    /// calls <paramref name="body"/> with the function index and length of each body that is now whole.
    /// </summary>
    public void Advance(byte[] bytes, int length, Action<int, int> body, CancellationToken cancellationToken)
    {
        if (_sections is null)
        {
            if (length < 8)
            {
                return;
            }

            var header = new Reader(bytes, 0, length);
            ModuleParser.ReadHeader(ref header);
            _position = header.Position;
            _sections = new(new ModuleData { Bytes = bytes, Limits = limits, Features = features }, poll, stop);
        }

        _sections.Module.Bytes = bytes;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_codeEnd >= 0)
            {
                if (!ReadCode(bytes, length, body, cancellationToken))
                {
                    return;
                }

                continue;
            }

            if (_position >= length || !HasNumber(bytes, _position + 1, length))
            {
                Needed = length + 1;
                return;
            }

            var reader = new Reader(bytes, _position, length);
            byte id = reader.Byte();
            uint size = reader.U32();
            if (size > (uint)(limits.MaxModuleSize - Math.Min(reader.Position, limits.MaxModuleSize)))
            {
                throw Reader.Error("length out of bounds", reader.Position);
            }

            if (id == CodeSection)
            {
                int end = reader.Position + (int)size;
                if (!HasNumber(bytes, reader.Position, Math.Min(length, end)))
                {
                    Needed = length + 1;
                    return;
                }

                _sections.Enter(id, reader.Position);
                var section = new Reader(bytes, reader.Position, end);
                _bodies = _sections.ReadBodyCount(ref section);
                _sections.Module.Bodies = _bodies;
                _position = section.Position;
                _codeEnd = end;
                CodeSize = (int)size;
            }
            else if (size > (uint)reader.Remaining)
            {
                Needed = reader.Position + (int)size;
                return;
            }
            else
            {
                _sections.Read(id, reader.Range(size), limits.MaxModuleSize);
                _position = reader.Position;
            }
        }
    }

    /// <summary>The module, once all <paramref name="length"/> bytes have been through <see cref="Advance"/>.</summary>
    public ModuleData Finish(int length) =>
        _sections is not null && _codeEnd < 0 && _position == length && _sections.Module.DataCount <= length
            ? _sections.Finish(length)
            : throw Reader.Error("unexpected end", length);

    // Whether the code section is done with.
    private bool ReadCode(byte[] bytes, int length, Action<int, int> body, CancellationToken cancellationToken)
    {
        int available = Math.Min(length, _codeEnd);
        ByteRange[] bodies = _bodies!;
        while (_body < bodies.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!HasNumber(bytes, _position, available))
            {
                Needed = Math.Min(_codeEnd, _position + ModuleValidator.ChunkBytes);
                return false;
            }

            var reader = new Reader(bytes, _position, available);
            uint size = reader.U32();
            if (size > (uint)(_codeEnd - reader.Position))
            {
                throw reader.Error("length out of bounds");
            }

            // Before the body is waited for or validated, as when the module is read in one piece.
            ModuleParser.CheckBodySize(size);
            if (size > (uint)reader.Remaining)
            {
                Needed = Math.Min(_codeEnd, Math.Max(reader.Position + (int)size, _position + ModuleValidator.ChunkBytes));
                return false;
            }

            bodies[_body] = reader.Range(size);
            _position = reader.Position;
            body(Module!.ImportedFunctionCount + _body, (int)size);
            _body++;
        }

        if (_position != _codeEnd)
        {
            throw Reader.Error("section size mismatch", _position);
        }

        _codeEnd = -1;
        return true;
    }

    // Whether a number starting here can be read, or be seen to be malformed: five bytes are the most one takes.
    private static bool HasNumber(byte[] bytes, int position, int available)
    {
        for (int i = position; i < available; i++)
        {
            if (bytes[i] < 0x80 || i - position == 4)
            {
                return true;
            }
        }

        return false;
    }
}

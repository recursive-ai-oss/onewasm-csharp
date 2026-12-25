using RecursiveAI.OneWasm.Vectors;

namespace RecursiveAI.OneWasm.Fuzz;

/// <summary>
/// Writes a random valid module: a few functions of typed random code over locals, globals, one memory, one
/// table, blocks, loops and branches of every kind, direct and indirect calls, every vector instruction, and one
/// host import. Some functions also throw, catch and make tail calls, between others that do not.
/// </summary>
internal sealed class ModuleGenerator(Random random)
{
    private const byte I32 = 0x7F;
    private const byte I64 = 0x7E;
    private const byte F32 = 0x7D;
    private const byte F64 = 0x7C;
    private const byte V128 = 0x7B;
    private const byte FuncRef = 0x70;
    private const byte ExnRef = 0x69;

    private static readonly byte[] Numbers = [I32, I64, F32, F64, V128];

    // The signatures of the types section. Type 0 is the host's, type 1 the two-value block's.
    private static readonly (byte[] Parameters, byte[] Results)[] Types =
    [
        ([I32], [I32]),
        ([I32, I64], [I32, I64]),
        ([], []),
        ([I32], [I64]),
        ([I64, F64], [F64]),
        ([F32, I32], [F32]),
        ([I32, F32], [I32, F32]),
        ([], [I32]),
        ([V128], [V128]),
        ([V128, I32, V128], [V128, I32]),
        ([I32], []),
    ];

    // Opcode (0x100 and up stands for the 0xFC prefix), operand types, result type.
    private static readonly (int Opcode, byte[] Operands, byte Result)[] Operators = MakeOperators();

    private readonly List<byte> _code = [];
    private readonly List<(byte[] Carried, bool Loop)> _labels = [];
    private byte[] _locals = [];
    private int[] _functions = [];
    private int _budget;
    private byte[] _results = [];

    // Whether the function being written may use exceptions and tail calls.
    private bool _exotic;

    // A module with a huge function is tame: nothing in it traps or leaves early by chance, so that execution gets
    // through all of that function. Loops count, branches go only forward, and throws are caught.
    private bool _tame;
    private int _function;
    private int _tries;
    private int _loops;

    // Loops nest no deeper than this, and each depth has a counter of its own.
    private const int LoopDepths = 8;

    /// <summary>The index among the module's functions of the huge one, past what is optimised, or -1.</summary>
    public int Huge { get; private set; } = -1;

    public static long Interesting(Random random) => random.Next(8) switch
    {
        0 => 0,
        1 => -1,
        2 => int.MinValue,
        3 => long.MinValue,
        4 => 1,
        5 => random.NextInt64(),
        6 => random.Next(65536 * 2),
        _ => random.Next(-100, 100),
    };

    public static long FloatBits(Random random, bool wide)
    {
        double value = random.Next(10) switch
        {
            0 => 0.0,
            1 => -0.0,
            2 => double.PositiveInfinity,
            3 => double.NegativeInfinity,
            4 => 2147483648.0,
            5 => -9223372036854775808.0,
            6 => random.NextDouble() * 100,
            7 => 4294967295.5,
            _ => random.Next(-100, 100) + 0.5,
        };
        if (random.Next(6) == 0)
        {
            // NaNs, quiet and signalling, of both signs.
            long payload = random.Next(1, 1 << 20);
            long sign = random.Next(2) == 0 ? 0 : 1;
            return wide
                ? (sign << 63) | 0x7FF0_0000_0000_0000 | ((long)random.Next(2) << 51) | payload
                : (int)((sign << 31) | 0x7F80_0000 | ((long)random.Next(2) << 22) | payload);
        }

        return wide ? BitConverter.DoubleToInt64Bits(value) : BitConverter.SingleToInt32Bits((float)value);
    }

    public byte[] Module()
    {
        _functions = [.. Enumerable.Range(0, 2 + random.Next(4)).Select(_ => 1 + random.Next(Types.Length - 1))];
        _tame = random.Next(8) == 0;
        Huge = _tame ? _functions.Length : -1;
        var bodies = new List<byte[]>();
        foreach (int type in _functions)
        {
            bodies.Add(Body(type));
            _function++;
        }

        if (_tame)
        {
            // Last, so that its calls go to functions before it and nothing recurses.
            int type = 1 + random.Next(Types.Length - 1);
            _functions = [.. _functions, type];
            bodies.Add(Body(type));
        }

        var exports = new List<byte[]> { Export("m", 2, 0), Export("g0", 3, 0), Export("g1", 3, 1), Export("g2", 3, 2), Export("g3", 3, 3) };
        exports.Add(Export("g4", 3, 4));
        exports.Add(Export("t", 4, 0));
        exports.AddRange(_functions.Select((_, i) => Export($"f{i}", 0, i + 1)));

        return
        [
            0, (byte)'a', (byte)'s', (byte)'m', 1, 0, 0, 0,
            .. Section(1, Vector(Types.Select(t => (byte[])[0x60, .. Vector(t.Parameters), .. Vector(t.Results)]))),
            .. Section(2, [1, 1, (byte)'h', 1, (byte)'h', 0, 0]),
            .. Section(3, Vector(_functions.Select(t => (byte[])[(byte)t]))),
            .. Section(4, [1, FuncRef, 1, 8, 16]),
            .. Section(5, [1, 1, 8, 24]),
            // Tag 0 carries an i32, tag 1 nothing.
            .. Section(13, [2, 0, (byte)(Types.Length - 1), 0, 2]),
            .. Section(6, [5, I32, 1, 0x41, 5, 0x0B, I64, 1, 0x42, 9, 0x0B, F32, 1, 0x43, 0, 0, 0x80, 0x3F, 0x0B, F64, 1, 0x44, 0, 0, 0, 0, 0, 0, 0xF0, 0x3F, 0x0B, V128, 1, 0xFD, 0x0C, 1, 0, 0, 0, 2, 0, 0, 0, 3, 0, 0, 0, 0, 0, 0xC0, 0x7F, 0x0B]),
            .. Section(7, Vector(exports)),
            .. Section(9, [1, 0, 0x41, 0, 0x0B, .. Vector(Enumerable.Range(0, 6).Select(_ => Leb((ulong)random.Next(_functions.Length + 1))))]),
            .. Section(12, [1]),
            .. Section(10, Vector(bodies.Select(b => (byte[])[.. Leb((ulong)b.Length), .. b]))),
            .. Section(11, [1, 1, 4, 1, 2, 3, 4]),
        ];
    }

    private static (int, byte[], byte)[] MakeOperators()
    {
        var all = new List<(int, byte[], byte)>();
        void Add(int first, int last, byte result, params byte[] operands)
        {
            for (int i = first; i <= last; i++)
            {
                all.Add((i, operands, result));
            }
        }

        Add(0x45, 0x45, I32, I32);
        Add(0x46, 0x4F, I32, I32, I32);
        Add(0x50, 0x50, I32, I64);
        Add(0x51, 0x5A, I32, I64, I64);
        Add(0x5B, 0x60, I32, F32, F32);
        Add(0x61, 0x66, I32, F64, F64);
        Add(0x67, 0x69, I32, I32);
        Add(0x6A, 0x78, I32, I32, I32);
        Add(0x79, 0x7B, I64, I64);
        Add(0x7C, 0x8A, I64, I64, I64);
        Add(0x8B, 0x91, F32, F32);
        Add(0x92, 0x98, F32, F32, F32);
        Add(0x99, 0x9F, F64, F64);
        Add(0xA0, 0xA6, F64, F64, F64);
        Add(0xA7, 0xA7, I32, I64);
        Add(0xA8, 0xA9, I32, F32);
        Add(0xAA, 0xAB, I32, F64);
        Add(0xAC, 0xAD, I64, I32);
        Add(0xAE, 0xAF, I64, F32);
        Add(0xB0, 0xB1, I64, F64);
        Add(0xB2, 0xB3, F32, I32);
        Add(0xB4, 0xB5, F32, I64);
        Add(0xB6, 0xB6, F32, F64);
        Add(0xB7, 0xB8, F64, I32);
        Add(0xB9, 0xBA, F64, I64);
        Add(0xBB, 0xBB, F64, F32);
        Add(0xBC, 0xBC, I32, F32);
        Add(0xBD, 0xBD, I64, F64);
        Add(0xBE, 0xBE, F32, I32);
        Add(0xBF, 0xBF, F64, I64);
        Add(0xC0, 0xC1, I32, I32);
        Add(0xC2, 0xC4, I64, I64);
        Add(0x100, 0x101, I32, F32);
        Add(0x102, 0x103, I32, F64);
        Add(0x104, 0x105, I64, F32);
        Add(0x106, 0x107, I64, F64);
        return [.. all];
    }

    private static byte[] Leb(ulong value)
    {
        var bytes = new List<byte>();
        for (; value >= 0x80; value >>= 7)
        {
            bytes.Add((byte)(value | 0x80));
        }

        bytes.Add((byte)value);
        return [.. bytes];
    }

    private static byte[] Signed(long value)
    {
        var bytes = new List<byte>();
        while (value is < -64 or > 63)
        {
            bytes.Add((byte)(value | 0x80));
            value >>= 7;
        }

        bytes.Add((byte)(value & 0x7F));
        return [.. bytes];
    }

    private static byte[] Vector(IEnumerable<byte[]> items)
    {
        byte[][] all = [.. items];
        return [.. Leb((ulong)all.Length), .. all.SelectMany(i => i)];
    }

    private static byte[] Vector(byte[] bytes) => [.. Leb((ulong)bytes.Length), .. bytes];

    private static byte[] Section(byte id, byte[] content) => [id, .. Leb((ulong)content.Length), .. content];

    private static byte[] Export(string name, byte kind, int index) =>
        [(byte)name.Length, .. name.Select(c => (byte)c), kind, .. Leb((ulong)index)];

    private byte[] Body(int type)
    {
        (byte[] parameters, byte[] results) = Types[type];
        byte[] declared =
        [
            .. Enumerable.Range(0, 1 + random.Next(_function == Huge ? 80 : 8))
                .Select(i => i < 5 ? Numbers[random.Next(Numbers.Length)] : Numbers[i % Numbers.Length]),
        ];
        _locals = [.. parameters, .. declared];
        _code.Clear();
        _labels.Clear();
        _labels.Add((results, false));
        _budget = 60 + random.Next(200);
        _results = results;
        _exotic = random.Next(3) == 0;
        Statements(0);
        if (_function == Huge)
        {
            for (int size = 12_000 + random.Next(14_000); _code.Count < size;)
            {
                _budget = 60 + random.Next(200);
                Statements(0);
            }
        }

        foreach (byte result in results)
        {
            Value(result, 0);
        }

        _code.Add(0x0B);
        // The loop counters come after the locals anything else picks from.
        return [.. Vector([.. declared.Select(t => (byte[])[1, t]), [LoopDepths, I32]]), .. _code];
    }

    private void Emit(params ReadOnlySpan<byte> bytes) => _code.AddRange(bytes);

    private void Statements(int depth)
    {
        for (int count = random.Next(1, 6); count > 0 && _budget > 0; count--)
        {
            if (!Statement(depth))
            {
                return;
            }
        }
    }

    private int Local(byte type)
    {
        int[] of = [.. Enumerable.Range(0, _locals.Length).Where(i => _locals[i] == type)];
        return of.Length == 0 ? -1 : of[random.Next(of.Length)];
    }

    // Writes instructions that leave nothing; false when what follows cannot be reached.
    private bool Statement(int depth)
    {
        _budget--;

        // Now and then a long run of instructions, which is charged by its length.
        if (random.Next(40) == 0)
        {
            for (int i = random.Next(30, 300); i > 0; i--)
            {
                Emit(0x41, 1, 0x1A);
            }
        }

        if (_exotic && random.Next(5) == 0)
        {
            return Exotic(depth);
        }

        byte type = Numbers[random.Next(Numbers.Length)];
        switch (random.Next(depth < 4 ? 20 : 9))
        {
            case 0 when Local(type) is >= 0 and int local:
                Value(type, depth + 1);
                Emit(0x21, (byte)local);
                return true;
            case 1:
                Value(type, depth + 1);
                Emit(0x24, (byte)Array.IndexOf(Numbers, type));
                return true;
            case 2 when type == V128:
                VectorStore(depth);
                return true;
            case 2:
            {
                (byte opcode, int align) = type == I32 ? ((byte)(random.Next(3) == 0 ? 0x3A : 0x36), 0)
                    : type == I64 ? ((byte)(0x3C + random.Next(3)), 0)
                    : type == F32 ? ((byte)0x38, 2) : ((byte)0x39, 3);
                if (type == I64 && random.Next(3) == 0)
                {
                    opcode = 0x37;
                }

                Address(depth);
                Value(type, depth + 1);
                Emit(opcode, (byte)align);
                _code.AddRange(Leb((ulong)random.Next(64)));
                return true;
            }

            case 3:
                Value(type, depth + 1);
                Emit(0x1A);
                return true;
            case 4:
            {
                // br_if to any label; the values it carries stay when not taken and are dropped here.
                int label = random.Next(_labels.Count);
                if (_tame && (label == 0 || _labels[label].Loop))
                {
                    return true;
                }

                byte[] carried = _labels[label].Carried;
                foreach (byte value in carried)
                {
                    Value(value, depth + 1);
                }

                Value(I32, depth + 1);
                Emit(0x0D, (byte)(_labels.Count - 1 - label));
                foreach (byte _ in carried)
                {
                    Emit(0x1A);
                }

                return true;
            }

            case 5 when random.Next(3) == 0:
            {
                switch (random.Next(5))
                {
                    case 0:
                        Emit(0x41, 1, 0x40, 0, 0x1A);
                        break;
                    case 1:
                        Address(depth);
                        Value(I32, depth + 1);
                        Emit(0x41, (byte)random.Next(60), 0xFC, 11, 0);
                        break;
                    case 2:
                        Address(depth);
                        Address(depth);
                        Emit(0x41, (byte)random.Next(60), 0xFC, 10, 0, 0);
                        break;
                    case 3:
                        Address(depth);
                        Emit(0x41, (byte)random.Next(_tame ? 2 : 4), 0x41, (byte)random.Next(3), 0xFC, 8, 0, 0);
                        break;
                    default:
                        // Table: move an element, or grow.
                        if (random.Next(2) == 0)
                        {
                            Emit(0x41, (byte)random.Next(_tame ? 8 : 10), 0x41, (byte)random.Next(_tame ? 8 : 9), 0x25, 0, 0x26, 0);
                        }
                        else
                        {
                            Emit(0xD0, FuncRef, 0x41, 1, 0xFC, 15, 0, 0x1A);
                        }

                        break;
                }

                return true;
            }

            case 6:
                Call(depth, null);
                return true;
            case 7 when !_tame && random.Next(6) == 0:
            {
                int label = random.Next(_labels.Count);
                foreach (byte value in _labels[label].Carried)
                {
                    Value(value, depth + 1);
                }

                if (random.Next(12) == 0)
                {
                    Emit(0x00);
                }
                else
                {
                    Emit(0x0C, (byte)(_labels.Count - 1 - label));
                }

                return false;
            }

            case 9 or 10:
                Emit(0x02, 0x40);
                Nested([], false, depth);
                return true;
            case 11 or 12 or 13 when !_tame || _loops < LoopDepths:
                Emit(0x03, 0x40);
                _labels.Add(([], true));
                int counter = _locals.Length + _loops++;
                Statements(depth + 1);
                if (_tame)
                {
                    // Again until the counter is a multiple of four.
                    Emit(0x20, (byte)counter, 0x41, 1, 0x6A, 0x22, (byte)counter, 0x41, 3, 0x71);
                }
                else
                {
                    Value(I32, depth + 1);
                }

                _loops--;
                Emit(0x0D, 0, 0x0B);
                _labels.RemoveAt(_labels.Count - 1);
                return true;
            case 14 or 15:
                Value(I32, depth + 1);
                Emit(0x04, 0x40);
                _labels.Add(([], false));
                Statements(depth + 1);
                if (random.Next(2) == 0)
                {
                    Emit(0x05);
                    Statements(depth + 1);
                }

                Emit(0x0B);
                _labels.RemoveAt(_labels.Count - 1);
                return true;
            case 16 or 17:
            {
                // br_table: the targets must carry what the default does.
                int[] targetable = [.. Enumerable.Range(0, _labels.Count).Where(i => !_tame || (i > 0 && !_labels[i].Loop))];
                if (targetable.Length == 0)
                {
                    return true;
                }

                int fallback = targetable[random.Next(targetable.Length)];
                byte[] carried = _labels[fallback].Carried;
                int[] alike = [.. targetable.Where(i => _labels[i].Carried.SequenceEqual(carried))];
                Emit(0x02, 0x40);
                _labels.Add(([], false));
                if (carried.Length == 0)
                {
                    alike = [.. alike, _labels.Count - 1];
                }

                foreach (byte value in carried)
                {
                    Value(value, depth + 1);
                }

                Value(I32, depth + 1);
                int targets = random.Next(5);
                Emit(0x0E, (byte)targets);
                for (int i = 0; i < targets; i++)
                {
                    Emit((byte)(_labels.Count - 1 - alike[random.Next(alike.Length)]));
                }

                Emit((byte)(_labels.Count - 1 - fallback), 0x0B);
                _labels.RemoveAt(_labels.Count - 1);
                return true;
            }

            default:
                if (Local(type) is >= 0 and int target)
                {
                    Value(type, depth + 1);
                    Emit(0x21, (byte)target);
                }

                return true;
        }
    }

    // A throw, a catch or a tail call; false when what follows cannot be reached.
    private bool Exotic(int depth)
    {
        int form = random.Next(depth < 4 ? 6 : 2);

        // Tail calls leave a function interpreted, and a throw with no handler around it ends the call.
        if (_tame && (form == 1 || (form == 0 && _tries == 0)))
        {
            return true;
        }

        switch (form)
        {
            case 0:
                // Throws one time in a few.
                Value(I32, depth + 1);
                Emit(0x41, 3, 0x71, 0x45, 0x04, 0x40);
                _labels.Add(([], false));
                if (random.Next(2) == 0)
                {
                    Value(I32, depth + 1);
                    Emit(0x08, 0);
                }
                else
                {
                    Emit(0x08, 1);
                }

                Emit(0x0B);
                _labels.RemoveAt(_labels.Count - 1);
                return true;
            case 1:
            {
                int[] alike = [.. Enumerable.Range(0, _functions.Length).Where(i => Types[_functions[i]].Results.SequenceEqual(_results))];
                if (alike.Length == 0 || _budget <= 0 || depth > 6)
                {
                    return true;
                }

                _budget -= 3;
                int callee = alike[random.Next(alike.Length)];
                Value(I32, depth + 1);
                Emit(0x04, 0x40);
                _labels.Add(([], false));
                foreach (byte parameter in Types[_functions[callee]].Parameters)
                {
                    Value(parameter, depth + 1);
                }

                if (random.Next(3) == 0)
                {
                    Emit(0x41, (byte)random.Next(7), 0x13, (byte)_functions[callee], 0);
                }
                else
                {
                    Emit(0x12, (byte)(callee + 1));
                }

                Emit(0x0B);
                _labels.RemoveAt(_labels.Count - 1);
                return true;
            }

            case 2:
                // try_table with a clause for each tag and one for the rest.
                Emit(0x02, 0x40, 0x02, 0x40, 0x02, I32);
                _labels.Add(([], false));
                _labels.Add(([], false));
                _labels.Add(([I32], false));
                Emit(0x1F, 0x40, 3, 0, 0, 0, 0, 1, 1, 2, 1);
                Try(depth);
                Emit(0x0C, 2, 0x0B);
                _labels.RemoveAt(_labels.Count - 1);
                Emit(0x24, (byte)Array.IndexOf(Numbers, I32), 0x0B);
                _labels.RemoveAt(_labels.Count - 1);
                Emit(0x0B);
                _labels.RemoveAt(_labels.Count - 1);
                return true;
            case 3:
            {
                // The older form: a handler for each tag and one for the rest, any of which may rethrow.
                Emit(0x06, 0x40);
                _labels.Add(([], false));
                _tries++;
                Statements(depth + 1);
                _tries--;
                Emit(0x07, 0, 0x24, (byte)Array.IndexOf(Numbers, I32));
                Handler(depth);
                Emit(0x07, 1);
                Handler(depth);
                if (random.Next(2) == 0)
                {
                    Emit(0x19);
                    Handler(depth);
                }

                Emit(0x0B);
                _labels.RemoveAt(_labels.Count - 1);
                return true;
            }

            case 4:
            {
                // A try that hands what is thrown in it to a block further out, the function among them.
                int target = random.Next(_labels.Count);
                Emit(0x06, 0x40);
                _labels.Add(([], false));
                // Handing on may pass by the handler around it.
                int tries = _tries;
                _tries = 0;
                Statements(depth + 1);
                _tries = tries;
                Emit(0x18, (byte)target);
                _labels.RemoveAt(_labels.Count - 1);
                return true;
            }

            default:
                // Catch whatever comes as a reference, and throw it on or drop it.
                Emit(0x02, 0x40, 0x02, ExnRef);
                _labels.Add(([], false));
                _labels.Add(([ExnRef], false));
                Emit(0x1F, 0x40, 1, 3, 0);
                Try(depth);
                Emit(0x0C, 1, 0x0B);
                _labels.RemoveAt(_labels.Count - 1);
                Emit(!_tame && random.Next(2) == 0 ? (byte)0x0A : (byte)0x1A, 0x0B);
                _labels.RemoveAt(_labels.Count - 1);
                return true;
        }
    }

    private void Handler(int depth)
    {
        Statements(depth + 1);
        if (!_tame && random.Next(3) == 0)
        {
            Value(I32, depth + 1);
            Emit(0x04, 0x40, 0x09, 1, 0x0B);
        }
    }

    // The body of a try_table, where a throw is caught.
    private void Try(int depth)
    {
        _tries++;
        Nested([], false, depth);
        _tries--;
    }

    private void Nested(byte[] carried, bool loop, int depth)
    {
        _labels.Add((carried, loop));
        Statements(depth + 1);
        foreach (byte value in carried)
        {
            Value(value, depth + 1);
        }

        Emit(0x0B);
        _labels.RemoveAt(_labels.Count - 1);
    }

    // Mostly inside the first page, sometimes at the memory's end, sometimes anywhere.
    private void Address(int depth)
    {
        if (random.Next(8) == 0 && !_tame)
        {
            // A few bytes to either side of the last one, which a growth moves.
            Emit(0x3F, 0, 0x41, 16, 0x74, 0x41, (byte)random.Next(20), 0x6B, 0x41, (byte)random.Next(4), 0x6A);
            return;
        }

        Value(I32, depth + 1);
        if (random.Next(10) != 0 || _tame)
        {
            Emit(0x41, 0xFF, 0x3F, 0x71);
        }
    }

    // A call of a function whose results end with the wanted type (any function when null); the rest is dropped.
    private bool Call(int depth, byte? wanted)
    {
        bool indirect = !_tame && random.Next(3) == 0;
        int[] candidates =
        [
            .. Enumerable.Range(0, (_tame ? _function : _functions.Length) + 1).Where(i =>
                wanted is null || Types[i == 0 ? 0 : _functions[i - 1]].Results is [.., var last] && last == wanted),
        ];
        if (candidates.Length == 0 || _budget <= 0 || depth > 6)
        {
            return false;
        }

        _budget -= 3;
        int function = candidates[random.Next(candidates.Length)];
        int type = function == 0 ? 0 : _functions[function - 1];
        foreach (byte parameter in Types[type].Parameters)
        {
            Value(parameter, depth + 1);
        }

        // The host throws for an argument whose low bits are 110.
        if (_tame && function == 0)
        {
            Emit(0x41, 0x7D, 0x71);
        }

        if (indirect)
        {
            Emit(0x41, (byte)random.Next(7), 0x11, (byte)type, 0);
        }
        else
        {
            Emit(0x10, (byte)function);
        }

        byte[] results = Types[type].Results;
        for (int i = wanted is null ? 0 : 1; i < results.Length; i++)
        {
            Emit(0x1A);
        }

        // The wanted value is the last result; any before it goes under it, so take it through a local.
        if (wanted is not null && results.Length > 1)
        {
            _code.RemoveRange(_code.Count - (results.Length - 1), results.Length - 1);
            int local = Local(wanted.Value);
            if (local < 0)
            {
                Emit(0x1A, 0x1A);
                Constant(wanted.Value);
            }
            else
            {
                Emit(0x21, (byte)local, 0x1A, 0x20, (byte)local);
            }
        }

        return true;
    }

    private void Constant(byte type)
    {
        switch (type)
        {
            case I32:
                Emit(0x41);
                _code.AddRange(Signed((int)Interesting(random)));
                break;
            case I64:
                Emit(0x42);
                _code.AddRange(Signed(Interesting(random)));
                break;
            case F32:
                Emit(0x43);
                _code.AddRange(BitConverter.GetBytes((int)FloatBits(random, false)));
                break;
            case V128:
                Emit(0xFD, 0x0C);
                VectorBytes();
                break;
            default:
                Emit(0x44);
                _code.AddRange(BitConverter.GetBytes(FloatBits(random, true)));
                break;
        }
    }

    private void Leaf(byte type)
    {
        if (type == ExnRef)
        {
            Emit(0xD0, ExnRef);
            return;
        }

        if (random.Next(3) != 0 && Local(type) is >= 0 and int local)
        {
            Emit(0x20, (byte)local);
        }
        else if (random.Next(4) == 0)
        {
            Emit(0x23, (byte)Array.IndexOf(Numbers, type));
        }
        else
        {
            Constant(type);
        }
    }

    // Writes instructions that leave one value of the type.
    private void Value(byte type, int depth)
    {
        if (--_budget <= 0 || depth > 7 || type == ExnRef)
        {
            Leaf(type);
            return;
        }

        // Vectors come from vector instructions, and so do some scalars.
        int choice = random.Next(14);
        if (choice <= 5 && (type == V128 || random.Next(4) == 0))
        {
            Vector(type, depth);
            return;
        }

        switch (choice)
        {
            case 0 or 1 or 2 or 3 or 4:
            {
                // Truncation that traps is left out of a tame module; its divisors are made odd.
                var matching = Operators
                    .Where(o => o.Result == type && !(_tame && o.Opcode is (>= 0xA8 and <= 0xAB) or (>= 0xAE and <= 0xB1)))
                    .ToArray();
                (int opcode, byte[] operands, _) = matching[random.Next(matching.Length)];
                foreach (byte operand in operands)
                {
                    Value(operand, depth + 1);
                }

                if (_tame && opcode is >= 0x6D and <= 0x70)
                {
                    Emit(0x41, 1, 0x72);
                }
                else if (_tame && opcode is >= 0x7F and <= 0x82)
                {
                    Emit(0x42, 1, 0x84);
                }

                if (opcode >= 0x100)
                {
                    Emit(0xFC, (byte)(opcode - 0x100));
                }
                else
                {
                    Emit((byte)opcode);
                }

                return;
            }

            case 5:
            {
                (byte opcode, int align) = type == I32 ? ((byte)(random.Next(2) == 0 ? 0x28 : 0x2C + random.Next(4)), 0)
                    : type == I64 ? ((byte)(random.Next(2) == 0 ? 0x29 : 0x30 + random.Next(6)), 0)
                    : type == F32 ? ((byte)0x2A, 2) : ((byte)0x2B, 3);
                Address(depth);
                Emit(opcode, (byte)align);
                _code.AddRange(Leb((ulong)random.Next(64)));
                return;
            }

            case 6:
                Value(type, depth + 1);
                Value(type, depth + 1);
                Value(I32, depth + 1);
                Emit(0x1B);
                return;
            case 7 when Local(type) is >= 0 and int local:
                Value(type, depth + 1);
                Emit(0x22, (byte)local);
                return;
            case 8:
                Emit(0x02, type);
                _labels.Add(([type], false));
                Statements(depth + 1);
                if (random.Next(2) == 0)
                {
                    // A value under a br_if, so the branch has to move what it carries.
                    Value(I64, depth + 1);
                    Value(type, depth + 1);
                    Value(I32, depth + 1);
                    Emit(0x0D, 0, 0x1A, 0x1A);
                }

                Value(type, depth + 1);
                Emit(0x0B);
                _labels.RemoveAt(_labels.Count - 1);
                return;
            case 9:
                Value(I32, depth + 1);
                Emit(0x04, type);
                Nested([type], false, depth);
                _code.RemoveAt(_code.Count - 1);
                Emit(0x05);
                Nested([type], false, depth);
                return;
            case 10 when type is I32 or I64:
                // The two-value block, used for one of its values.
                Value(I32, depth + 1);
                Value(I64, depth + 1);
                Emit(0x02, 1);
                _labels.Add(([I32, I64], false));
                Statements(depth + 1);
                Emit(0x0B);
                _labels.RemoveAt(_labels.Count - 1);
                if (type == I32)
                {
                    Emit(0x1A);
                }
                else if (Local(I64) is >= 0 and int kept)
                {
                    Emit(0x21, (byte)kept, 0x1A, 0x20, (byte)kept);
                }
                else
                {
                    Emit(0xA7, 0x6A, 0xAC);
                }

                return;
            case 11 when Call(depth, type):
                return;
            case 12 when type == I32:
                if (random.Next(2) == 0)
                {
                    Emit(0x3F, 0);
                }
                else
                {
                    Emit(0x41, (byte)random.Next(_tame ? 8 : 9), 0x25, 0, 0xD1);
                }

                return;
            default:
                Leaf(type);
                return;
        }
    }

    // Sixteen bytes of a constant: lanes of the values that matter to integers and floats.
    private void VectorBytes()
    {
        for (int half = 0; half < 2; half++)
        {
            long bits = random.Next(3) switch
            {
                0 => Interesting(random),
                1 => FloatBits(random, true),
                _ => (uint)FloatBits(random, false) | (FloatBits(random, false) << 32),
            };
            _code.AddRange(BitConverter.GetBytes(bits));
        }
    }

    // Writes a vector instruction that leaves one value of the type.
    private void Vector(byte result, int depth)
    {
        VectorInstruction[] matching = [.. VectorTable.All.Where(v => v.Result != default && v.Result.Code == result)];
        Instruction(matching[random.Next(matching.Length)], depth);
    }

    private void VectorStore(int depth)
    {
        VectorInstruction[] stores = [.. VectorTable.All.Where(v => v.Shape is VectorShape.Store or VectorShape.StoreLane)];
        Instruction(stores[random.Next(stores.Length)], depth);
    }

    private void Instruction(VectorInstruction vector, int depth)
    {
        bool memory = vector.Shape is VectorShape.Load or VectorShape.Store or VectorShape.LoadLane or VectorShape.StoreLane;
        WasmValueType[] parameters = vector.Parameters.ToArray();
        for (int i = 0; i < parameters.Length; i++)
        {
            if (memory && i == 0)
            {
                Address(depth);
            }
            else
            {
                Value((byte)parameters[i].Code, depth + 1);
            }
        }

        Emit(0xFD);
        _code.AddRange(Leb((ulong)vector.Code));
        if (memory)
        {
            Emit(0);
            _code.AddRange(Leb((ulong)random.Next(64)));
        }

        if (vector.Shape is VectorShape.LoadLane or VectorShape.StoreLane or VectorShape.Extract or VectorShape.Replace)
        {
            Emit((byte)random.Next(vector.Lanes));
        }
        else if (vector.Shape == VectorShape.Const)
        {
            VectorBytes();
        }
        else if (vector.Shape == VectorShape.Shuffle)
        {
            for (int i = 0; i < 16; i++)
            {
                Emit((byte)random.Next(32));
            }
        }
    }
}

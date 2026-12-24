using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using RecursiveAI.OneWasm.Runtime;
using RecursiveAI.OneWasm.Text;

namespace RecursiveAI.OneWasm.SpecTests;

// Argument values, result patterns and the "spectest" host module.
internal sealed partial class ScriptRunner
{
    private readonly Dictionary<string, HostReference> _references = new(StringComparer.Ordinal);
    private readonly Dictionary<string, WasmExtern> _host = new(StringComparer.Ordinal);

    /// <summary>What <c>(ref.extern n)</c> stands for.</summary>
    private sealed record HostReference(string Number);

    private WasmInstance Instantiate(WasmModule module)
    {
        var imports = new List<WasmExtern>();
        foreach (WasmImportDescriptor import in module.Imports)
        {
            WasmExtern? value = null;
            if (import.Module == "spectest")
            {
                value = Spectest(import.Name);
            }
            else if (_registered.TryGetValue(import.Module, out WasmInstance? instance))
            {
                instance.TryGetExport(import.Name, out value);
            }

            imports.Add(value ?? throw new WasmLinkException($"unknown import {import.Module}.{import.Name}"));
        }

        return _store.Instantiate(module, imports);
    }

    // The module the scripts import from. Its print functions are silent: standard output carries results.
    private WasmExtern? Spectest(string name)
    {
        if (_host.TryGetValue(name, out WasmExtern? known))
        {
            return known;
        }

        WasmExtern? made = name switch
        {
            "global_i32" => Global(666),
            "global_i64" => Global(666L),
            "global_f32" => Global(666.6f),
            "global_f64" => Global(666.6),
            "table" => _store.CreateTable(new(WasmValueType.FuncRef, 10, 20), WasmValue.FromFunction(null)),
            "memory" => _store.CreateMemory(new(1, 2)),
            "print" => _store.CreateFunction(() => { }),
            "print_i32" => _store.CreateFunction<int>(_ => { }),
            "print_i64" => _store.CreateFunction<long>(_ => { }),
            "print_f32" => _store.CreateFunction<float>(_ => { }),
            "print_f64" => _store.CreateFunction<double>(_ => { }),
            "print_i32_f32" => _store.CreateFunction<int, float>((_, _) => { }),
            "print_f64_f64" => _store.CreateFunction<double, double>((_, _) => { }),
            "table64" => _store.CreateTable(new(WasmValueType.FuncRef, 10, 20) { Is64 = true }, WasmValue.FromFunction(null)),
            _ => null,
        };
        if (made is not null)
        {
            _host[name] = made;
        }

        return made;

        WasmGlobal Global(WasmValue value) => _store.CreateGlobal(new(value.Type, false), value);
    }

    private HostReference Reference(string number) =>
        _references.TryGetValue(number, out HostReference? known) ? known : _references[number] = new(number);

    private WasmValue Argument(Node node)
    {
        switch (node.Head)
        {
            case "i32.const":
                return WasmValue.FromInt32((int)Integer(node[1], 32));
            case "i64.const":
                return WasmValue.FromInt64((long)Integer(node[1], 64));
            case "f32.const":
                return WasmValue.FromSingle(BitConverter.UInt32BitsToSingle((uint)Float(node[1], 32)));
            case "f64.const":
                return WasmValue.FromDouble(BitConverter.UInt64BitsToDouble(Float(node[1], 64)));
            case "v128.const":
                {
                    (int bits, bool isFloat) = Shape(node[1].Atom!);
                    Span<byte> bytes = stackalloc byte[16];
                    for (int i = 0; i < 128 / bits; i++)
                    {
                        ulong lane = isFloat ? Float(node[i + 2], bits) : Integer(node[i + 2], bits);
                        MemoryMarshal.AsBytes(new ReadOnlySpan<ulong>(in lane))[..(bits / 8)].CopyTo(bytes[(i * bits / 8)..]);
                    }

                    return WasmValue.FromVector128(Vector128.Create((ReadOnlySpan<byte>)bytes));
                }

            case "ref.null" when node.Items.Count > 1:
                return node[1].Atom switch
                {
                    "func" or "nofunc" => WasmValue.FromFunction(null),
                    "extern" or "noextern" => WasmValue.FromExternal(null),
                    "any" or "eq" or "i31" or "struct" or "array" or "none" => WasmValue.FromReference(WasmValueType.AnyRef, null),
                    "exn" or "noexn" => WasmValue.FromException(null),
                    _ => throw new UnsupportedException($"a null {node[1].Atom} argument"),
                };
            case "ref.extern":
                return WasmValue.FromExternal(Reference(node[1].Atom!));
            case "ref.host":
                return WasmValue.FromReference(WasmValueType.AnyRef, Reference(node[1].Atom!));
            default:
                throw new UnsupportedException($"argument {node.Head}");
        }
    }

    private static ulong Integer(Node node, int bits) =>
        Numbers.TryInteger(node.Atom, bits, out ulong value) ? value : throw new FailedException($"bad integer {node.Atom}");

    private static ulong Float(Node node, int bits) =>
        Numbers.TryFloat(node.Atom, bits, out ulong value) ? value : throw new FailedException($"bad float {node.Atom}");

    private static (int Bits, bool IsFloat) Shape(string shape) => shape switch
    {
        "i8x16" => (8, false),
        "i16x8" => (16, false),
        "i32x4" => (32, false),
        "i64x2" => (64, false),
        "f32x4" => (32, true),
        "f64x2" => (64, true),
        _ => throw new FailedException($"bad shape {shape}"),
    };

    // A float result against "nan:canonical" (only the quiet bit of the payload set), "nan:arithmetic" (the
    // quiet bit set) or exact bits. Either sign will do for the NaN patterns.
    private static bool FloatMatches(Node expected, ulong actual, int bits)
    {
        ulong quietNaN = bits == 32 ? 0x7FC0_0000UL : 0x7FF8_0000_0000_0000UL;
        ulong magnitude = actual & (ulong.MaxValue >> (65 - bits));
        return expected.Atom switch
        {
            "nan:canonical" => magnitude == quietNaN,
            "nan:arithmetic" => (actual & quietNaN) == quietNaN,
            _ => actual == Float(expected, bits),
        };
    }

    private bool Matches(Node expected, WasmValue actual)
    {
        switch (expected.Head)
        {
            case "either":
                return expected.Items.Skip(1).Any(alternative => Matches(alternative, actual));
            case "f32.const":
                return actual.Type == WasmValueType.F32
                    && FloatMatches(expected[1], BitConverter.SingleToUInt32Bits(actual.AsSingle()), 32);
            case "f64.const":
                return actual.Type == WasmValueType.F64
                    && FloatMatches(expected[1], BitConverter.DoubleToUInt64Bits(actual.AsDouble()), 64);
            case "i32.const" or "i64.const":
                return actual == Argument(expected);
            case "v128.const":
                {
                    if (actual.Type != WasmValueType.V128)
                    {
                        return false;
                    }

                    (int bits, bool isFloat) = Shape(expected[1].Atom!);
                    Span<byte> bytes = stackalloc byte[16];
                    actual.AsVector128().CopyTo(bytes);
                    for (int i = 0; i < 128 / bits; i++)
                    {
                        ulong lane = 0;
                        bytes.Slice(i * bits / 8, bits / 8).CopyTo(MemoryMarshal.AsBytes(new Span<ulong>(ref lane)));
                        if (isFloat ? !FloatMatches(expected[i + 2], lane, bits) : lane != Integer(expected[i + 2], bits))
                        {
                            return false;
                        }
                    }

                    return true;
                }

            default:
                return MatchesReference(expected, actual);
        }
    }

    private bool MatchesReference(Node expected, WasmValue actual)
    {
        if (!actual.Type.IsReference)
        {
            return false;
        }

        object? reference = actual.AsReference();
        switch (expected.Head)
        {
            case "ref.null":
                return reference is null;
            case "ref.func":
                return reference is WasmFunction;
            case "ref.extern" or "ref.host":
                return expected.Items.Count > 1 ? ReferenceEquals(reference, Reference(expected[1].Atom!)) : reference is not null;
            case "ref.i31":
                return reference is I31;
            case "ref.struct":
                return reference is WasmStruct;
            case "ref.array":
                return reference is WasmArray;
            case "ref.eq":
                return reference is I31 or WasmObject;
            case "ref.any":
                return reference is not null;
            default:
                throw new UnsupportedException($"result {expected.Head}");
        }
    }

    private static void AssertNaN(WasmValue[] results, bool canonical)
    {
        if (results is not [var result])
        {
            throw new FailedException("not one result");
        }

        var pattern = new Node { Start = 0, End = 0, Atom = canonical ? "nan:canonical" : "nan:arithmetic" };
        bool holds = result.Type == WasmValueType.F32
            ? FloatMatches(pattern, BitConverter.SingleToUInt32Bits(result.AsSingle()), 32)
            : result.Type == WasmValueType.F64
                && FloatMatches(pattern, BitConverter.DoubleToUInt64Bits(result.AsDouble()), 64);
        if (!holds)
        {
            throw new FailedException($"got {result}, expected {pattern.Atom}");
        }
    }
}

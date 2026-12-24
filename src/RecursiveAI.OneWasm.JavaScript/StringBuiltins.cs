using System.Buffers.Binary;
using System.Collections.Frozen;
using RecursiveAI.OneEcma;
using RecursiveAI.OneWasm.Runtime;
using RecursiveAI.OneWasm.Text;

namespace RecursiveAI.OneWasm.JavaScript;

internal sealed record StringBuiltin(WasmFunctionType Type, WasmHostCallback Run);

/// <summary>
/// The string builtins (WebAssembly JavaScript Interface, "String Builtins"). They work on the .NET string
/// inside the script value, without going through script. What they allocate and scan is charged to the store.
/// </summary>
internal static class StringBuiltins
{
    // The engine's default for the longest string script can make.
    private const int MaxLength = 536_870_888;

    private static readonly FrozenDictionary<string, StringBuiltin> All = Make();

    public static StringBuiltin? Find(string name) => All.GetValueOrDefault(name);

    // The signatures, as a module that imports them all: its types are the ones the specification names, each
    // alone in its recursion group, so that importing modules match them.
    private static FrozenDictionary<string, StringBuiltin> Make()
    {
        const string Signatures = """
            (module
              (type $chars (array (mut i16)))
              (import "" "cast" (func (param externref) (result (ref extern))))
              (import "" "test" (func (param externref) (result i32)))
              (import "" "fromCharCodeArray" (func (param (ref null $chars) i32 i32) (result (ref extern))))
              (import "" "intoCharCodeArray" (func (param externref (ref null $chars) i32) (result i32)))
              (import "" "fromCharCode" (func (param i32) (result (ref extern))))
              (import "" "fromCodePoint" (func (param i32) (result (ref extern))))
              (import "" "charCodeAt" (func (param externref i32) (result i32)))
              (import "" "codePointAt" (func (param externref i32) (result i32)))
              (import "" "length" (func (param externref) (result i32)))
              (import "" "concat" (func (param externref externref) (result (ref extern))))
              (import "" "substring" (func (param externref i32 i32) (result (ref extern))))
              (import "" "equals" (func (param externref externref) (result i32)))
              (import "" "compare" (func (param externref externref) (result i32))))
            """;
        return WasmModule.Compile(WasmText.ToBinary(Signatures)).Imports.ToFrozenDictionary(
            i => i.Name,
            i => new StringBuiltin((WasmFunctionType)i.Type, Body(i.Name)),
            StringComparer.Ordinal);
    }

    private static WasmHostCallback Body(string name) => name switch
    {
        "cast" => static (_, a, r) =>
        {
            Unwrap(a[0]);
            r[0] = WasmValue.FromReference(ResultType, a[0].Reference);
        },
        "test" => static (_, a, r) => r[0] = a[0].Reference is JsValue { IsString: true } ? 1 : 0,
        "fromCharCodeArray" => FromCharCodeArray,
        "intoCharCodeArray" => IntoCharCodeArray,
        "fromCharCode" => static (caller, a, r) =>
            r[0] = Made(caller, ((char)a[0].AsInt32()).ToString()),
        "fromCodePoint" => static (caller, a, r) =>
        {
            uint point = (uint)a[0].AsInt32();
            if (point > 0x10FFFF)
            {
                Traps.Throw(WasmTrapKind.Unspecified);
            }

            // A surrogate is a code point of its own here, as for String.fromCodePoint.
            r[0] = Made(caller, point <= 0xFFFF ? ((char)point).ToString() : char.ConvertFromUtf32((int)point));
        },
        "charCodeAt" => static (_, a, r) =>
        {
            string text = Unwrap(a[0]);
            r[0] = (int)text[Index(text, a[1])];
        },
        "codePointAt" => static (_, a, r) =>
        {
            string text = Unwrap(a[0]);
            int at = Index(text, a[1]);
            r[0] = char.IsHighSurrogate(text[at]) && at + 1 < text.Length && char.IsLowSurrogate(text[at + 1])
                ? char.ConvertToUtf32(text[at], text[at + 1])
                : text[at];
        },
        "length" => static (_, a, r) => r[0] = Unwrap(a[0]).Length,
        "concat" => static (caller, a, r) =>
        {
            string first = Unwrap(a[0]);
            string second = Unwrap(a[1]);
            Charge(caller, (long)first.Length + second.Length);
            r[0] = Track(caller, string.Concat(first, second));
        },
        "substring" => static (caller, a, r) =>
        {
            string text = Unwrap(a[0]);
            uint start = (uint)a[1].AsInt32();
            uint end = (uint)a[2].AsInt32();
            int length = start > end || start > (uint)text.Length
                ? 0
                : (int)(Math.Min(end, (uint)text.Length) - start);
            Charge(caller, length);
            r[0] = Track(caller, length == 0 ? "" : text.Substring((int)start, length));
        },
        "equals" => static (caller, a, r) =>
        {
            // Null equals null, and is the one thing that is not a string and does not trap.
            string? first = a[0].Reference is null ? null : Unwrap(a[0]);
            string? second = a[1].Reference is null ? null : Unwrap(a[1]);
            if (first is not null && second is not null && first.Length == second.Length)
            {
                caller.Store.ChargeHostWork(first.Length * 2L);
            }

            r[0] = string.Equals(first, second, StringComparison.Ordinal) ? 1 : 0;
        },
        "compare" => static (caller, a, r) =>
        {
            string first = Unwrap(a[0]);
            string second = Unwrap(a[1]);
            caller.Store.ChargeHostWork(Math.Min(first.Length, second.Length) * 2L);
            r[0] = Math.Sign(string.CompareOrdinal(first, second));
        },
        _ => throw new InvalidOperationException("Unknown builtin."),
    };

    private static WasmValueType ResultType { get; } = new(0x6F, nonNull: true);

    private static void FromCharCodeArray(WasmCaller caller, ReadOnlySpan<WasmValue> a, Span<WasmValue> r)
    {
        uint start = (uint)a[1].AsInt32();
        uint end = (uint)a[2].AsInt32();
        NumberArray array = Chars(a[0]);
        if (start > end || end > (uint)array.Length)
        {
            Traps.Throw(WasmTrapKind.ArrayOutOfBounds);
        }

        int length = (int)(end - start);
        Charge(caller, length);
        r[0] = Track(caller, string.Create(length, (array.Data, (int)start), static (text, from) =>
        {
            // Unit by unit: a decoder would replace surrogates that have no partner.
            ReadOnlySpan<byte> bytes = from.Data.AsSpan(from.Item2 * 2, text.Length * 2);
            for (int i = 0; i < text.Length; i++)
            {
                text[i] = (char)BinaryPrimitives.ReadUInt16LittleEndian(bytes[(i * 2)..]);
            }
        }));
    }

    private static void IntoCharCodeArray(WasmCaller caller, ReadOnlySpan<WasmValue> a, Span<WasmValue> r)
    {
        uint start = (uint)a[2].AsInt32();
        NumberArray array = Chars(a[1]);
        string text = Unwrap(a[0]);
        if (start + (ulong)text.Length > (ulong)array.Length)
        {
            Traps.Throw(WasmTrapKind.ArrayOutOfBounds);
        }

        caller.Store.ChargeHostWork(text.Length * 2L);
        Span<byte> bytes = array.Data.AsSpan((int)start * 2, text.Length * 2);
        for (int i = 0; i < text.Length; i++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(bytes[(i * 2)..], text[i]);
        }

        r[0] = text.Length;
    }

    // The signature has already checked that a reference here is an array of i16.
    private static NumberArray Chars(in WasmValue value)
    {
        if (value.Reference is not NumberArray array)
        {
            Traps.Throw(WasmTrapKind.NullReference);
            return null!;
        }

        return array;
    }

    private static string Unwrap(in WasmValue value)
    {
        if (value.Reference is not JsValue { IsString: true } script)
        {
            Traps.Throw(WasmTrapKind.CastFailure);
            return null!;
        }

        return script.AsString;
    }

    private static int Index(string text, in WasmValue index)
    {
        uint at = (uint)index.AsInt32();
        if (at >= (uint)text.Length)
        {
            Traps.Throw(WasmTrapKind.ArrayOutOfBounds);
        }

        return (int)at;
    }

    private static long Bytes(long length) => 64 + (2 * length);

    // Before a string of that length is made.
    private static void Charge(WasmCaller caller, long length)
    {
        if (length > MaxLength)
        {
            Traps.Limit(WasmLimitKind.Memory, "A string is longer than the engine allows.");
        }

        caller.Store.ChargeHostAllocation(Bytes(length));
    }

    // The boxed value is what WebAssembly holds; the charge lasts while it is reachable.
    private static WasmValue Track(WasmCaller caller, string text)
    {
        object made = JsValue.FromString(text);
        caller.Store.TrackHostAllocation(made, Bytes(text.Length));
        return WasmValue.FromReference(ResultType, made);
    }

    private static WasmValue Made(WasmCaller caller, string text)
    {
        Charge(caller, text.Length);
        return Track(caller, text);
    }
}

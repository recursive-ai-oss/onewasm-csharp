using System.Text;
using RecursiveAI.OneEcma;

namespace RecursiveAI.OneWasm.JavaScript;

// The WebAssemblyCompileOptions dictionary.
internal sealed partial class RealmBinding
{
    // Web IDL reads the members in the order of their names.
    private CompileOptions ReadCompileOptions(JsValue value, string member)
    {
        if (value.IsUndefined || value.IsNull)
        {
            return CompileOptions.None;
        }

        JsObject options = value.IsObject ? value.AsObject! : throw TypeError($"{member}: the options must be an object.");
        JsValue builtins = _realm.Get(options, "builtins");
        string[] sets = builtins.IsUndefined ? [] : [.. Sequence(builtins).Select(ToUsvString)];
        JsValue strings = _realm.Get(options, "importedStringConstants");
        return new CompileOptions(sets, strings.IsUndefined || strings.IsNull ? null : ToUsvString(strings));
    }

    // A USVString: a surrogate without its partner becomes U+FFFD.
    private string ToUsvString(JsValue value)
    {
        string text = ToStringValue(value);
        var result = new StringBuilder(text.Length);
        Span<char> units = stackalloc char[2];
        foreach (Rune rune in text.EnumerateRunes())
        {
            result.Append(units[..rune.EncodeToUtf16(units)]);
        }

        return result.ToString();
    }
}

using System.Globalization;
using RecursiveAI.OneWasm.Runtime.Compiled;
using RecursiveAI.OneWasm.Runtime.Interpreter;
using RecursiveAI.OneWasm.Text;
using RecursiveAI.OneWasm.Vectors;

namespace RecursiveAI.OneWasm.Tests.Compiled;

/// <summary>
/// Functions that repeat each thing the compiled tier emits, few times and many: past some hundreds of
/// operations the .NET compiler stops tracking locals, and temporaries that cost nothing before take a slot each.
/// The worker compiles them with the .NET compiler's listing turned on, and says what bound each one had.
/// </summary>
internal static class FrameCases
{
    public const string Variable = "ONEWASM_FRAME_CASES";

    // A function has these locals after its parameter, in this order.
    private static readonly string[] Types = ["i32", "i64", "f32", "f64", "funcref", "externref", "v128"];

    private static string Get(string type) => $"(local.get {Array.IndexOf(Types, type) + 1}) ";

    private static string Set(string type) => $"(local.set {Array.IndexOf(Types, type) + 1}) ";

    private static string Gets(IEnumerable<string> types) => string.Concat(types.Select(Get));

    private static string Times(string text, int count) => string.Concat(Enumerable.Repeat(text, count));

    // Name, the module's other fields, one repetition, and what goes around them all.
    private static IEnumerable<(string Name, string Fields, string Once, string Before, string After)> Shapes()
    {
        (string, string, string, string, string) Plain(string name, string once, string fields = "") => (name, fields, once, "", "");
        (string, string, string, string, string) Operation(string name, string result, params string[] operands) =>
            Plain(name, $"{Gets(operands)}{name} {Set(result)}");

        foreach (string t in (string[])["i32", "i64"])
        {
            foreach (string o in (string[])["add", "sub", "mul", "div_s", "div_u", "rem_s", "rem_u", "and", "or", "xor", "shl", "shr_s", "shr_u", "rotl", "rotr"])
            {
                yield return Operation($"{t}.{o}", t, t, t);
            }

            foreach (string o in (string[])["eq", "ne", "lt_s", "lt_u", "gt_s", "gt_u", "le_s", "le_u", "ge_s", "ge_u"])
            {
                yield return Operation($"{t}.{o}", "i32", t, t);
            }

            foreach (string o in (string[])["clz", "ctz", "popcnt", "extend8_s", "extend16_s"])
            {
                yield return Operation($"{t}.{o}", t, t);
            }

            yield return Operation($"{t}.eqz", "i32", t);
            foreach (string from in (string[])["f32_s", "f32_u", "f64_s", "f64_u"])
            {
                yield return Operation($"{t}.trunc_{from}", t, from[..3]);
                yield return Operation($"{t}.trunc_sat_{from}", t, from[..3]);
            }
        }

        foreach (string t in (string[])["f32", "f64"])
        {
            foreach (string o in (string[])["add", "sub", "mul", "div", "min", "max", "copysign"])
            {
                yield return Operation($"{t}.{o}", t, t, t);
            }

            foreach (string o in (string[])["eq", "ne", "lt", "gt", "le", "ge"])
            {
                yield return Operation($"{t}.{o}", "i32", t, t);
            }

            foreach (string o in (string[])["abs", "neg", "ceil", "floor", "trunc", "nearest", "sqrt"])
            {
                yield return Operation($"{t}.{o}", t, t);
            }

            foreach (string from in (string[])["i32_s", "i32_u", "i64_s", "i64_u"])
            {
                yield return Operation($"{t}.convert_{from}", t, from[..3]);
            }
        }

        yield return Operation("i32.wrap_i64", "i32", "i64");
        yield return Operation("i64.extend_i32_s", "i64", "i32");
        yield return Operation("i64.extend_i32_u", "i64", "i32");
        yield return Operation("i64.extend32_s", "i64", "i64");
        yield return Operation("f32.demote_f64", "f32", "f64");
        yield return Operation("f64.promote_f32", "f64", "f32");
        yield return Operation("i32.reinterpret_f32", "i32", "f32");
        yield return Operation("i64.reinterpret_f64", "i64", "f64");
        yield return Operation("f32.reinterpret_i32", "f32", "i32");
        yield return Operation("f64.reinterpret_i64", "f64", "i64");

        foreach (string load in (string[])["i32.load", "i32.load8_s", "i32.load8_u", "i32.load16_s", "i32.load16_u", "i64.load", "i64.load8_s", "i64.load8_u", "i64.load16_s", "i64.load16_u", "i64.load32_s", "i64.load32_u", "f32.load", "f64.load"])
        {
            yield return Plain(load, $"({load} offset=4 (local.get 1)) {Set(load[..3])}");
        }

        foreach (string store in (string[])["i32.store", "i32.store8", "i32.store16", "i64.store", "i64.store8", "i64.store16", "i64.store32", "f32.store", "f64.store"])
        {
            yield return Plain(store, $"(local.get 1) {Get(store[..3])}{store} offset=4 ");
        }

        yield return Plain("nan", $"f32.const nan:0x200001 {Set("f32")}f64.const nan:0x4000000000001 {Set("f64")}");
        foreach (string t in Types)
        {
            string zero = t == "funcref" ? "ref.null func" : t == "externref" ? "ref.null extern"
                : t == "v128" ? "v128.const i64x2 0 0" : $"{t}.const 0";
            yield return Plain($"global {t}", "(global.set 0 (global.get 0)) ", $"(global (mut {t}) ({zero}))");
            yield return Plain($"select {t}", $"{Get(t)}{Get(t)}(local.get 1) (select (result {t})) {Set(t)}");
        }

        yield return Plain("ref", "(local.set 5 (ref.func 0)) (local.set 1 (ref.is_null (local.get 5))) (local.set 5 (ref.null func)) ", "(elem declare func 0)");
        const string Table = "(table 4 funcref) (elem func 0)";
        yield return Plain("table.get", $"(table.get 0 (local.get 1)) {Set("funcref")}", Table);
        yield return Plain("table.set", "(table.set 0 (local.get 1) (local.get 5)) ", Table);
        yield return Plain("table.size", "table.size 0 local.set 1 ", Table);
        yield return Plain("table.grow", "(table.grow 0 (local.get 5) (local.get 1)) local.set 1 ", Table);
        yield return Plain("table.fill", "(table.fill 0 (local.get 1) (local.get 5) (local.get 1)) ", Table);
        yield return Plain("table.copy", "(table.copy (local.get 1) (local.get 1) (local.get 1)) ", Table);
        yield return Plain("table.init", "(table.init 0 0 (local.get 1) (local.get 1) (local.get 1)) ", Table);
        yield return Plain("elem.drop", "elem.drop 0 ", Table);
        yield return Plain("memory.size", "memory.size local.set 1 ");
        yield return Plain("memory.grow", "(memory.grow (local.get 1)) local.set 1 ");
        yield return Plain("memory.copy", "(memory.copy (local.get 1) (local.get 1) (local.get 1)) ");
        yield return Plain("memory.fill", "(memory.fill (local.get 1) (local.get 1) (local.get 1)) ");
        yield return Plain("memory.init", "(memory.init 0 (local.get 1) (local.get 1) (local.get 1)) ", "(data \"x\")");
        yield return Plain("data.drop", "data.drop 0 ", "(data \"x\")");
        yield return Plain("unreachable", "(if (local.get 1) (then unreachable)) ");

        // Calls: by what is passed and returned, directly or not, and too many parameters for a direct method.
        foreach ((string name, int parameters, string[] from, string[] results) in ((string, int, string[], string[])[])
            [
                ("none", 0, Types, []), ("one", 1, Types, ["f32"]), ("mixed", 13, Types, ["f64"]),
                ("floats", 13, ["f32", "f64"], ["i32"]), ("wide", 50, ["funcref", "externref"], []),
                ("numbers", 50, ["i32", "i64", "f32", "f64"], []), ("vectors", 13, ["v128"], ["v128"]), ("many vectors", 20, ["v128"], ["v128", "i32", "v128"]), ("results", 0, Types, ["f32", "f64", "funcref", "f32", "f64", "i64"]),
            ])
        {
            string[] passed = [.. Enumerable.Range(0, parameters).Select(i => from[i % from.Length])];
            string type = $"(type $t (func (param {string.Join(' ', passed)}) (result {string.Join(' ', results)})))";
            string fields = $"{type} (func $g (type $t) unreachable) (table 1 funcref) (elem (i32.const 0) $g)";
            string drops = Times("drop ", results.Length);
            yield return Plain($"call {name}", $"{Gets(passed)}(call $g) {drops}", fields);
            yield return Plain($"call_indirect {name}", $"{Gets(passed)}(call_indirect (type $t) (local.get 1)) {drops}", fields);
        }

        // Values carried by branches, out of blocks and around loops.
        foreach ((string name, string[] carried) in ((string, string[])[])[("few", ["f32", "f64"]), ("many", [.. Times("ifdr", 5).Select(c => c switch { 'i' => "i32", 'f' => "f32", 'd' => "f64", _ => "funcref" })]), ("vectors", ["v128", "i32", "v128", "v128"])])
        {
            string results = $"(result {string.Join(' ', carried)})";
            string drops = Times("drop ", carried.Length);
            yield return ("br_if " + name, "", "(br_if 0 (local.get 1)) ", $"(block {results} i32.const 0 {Gets(carried)}", $"(br 0)) {drops}");
            yield return Plain("br_table " + name, $"(block {results} i32.const 0 {Gets(carried)}(br_table 0 0 0 (local.get 1))) {drops}");
            yield return Plain("block " + name, $"{Gets(carried)}(block (param {string.Join(' ', carried)}) {results}) {drops}");
            yield return ("loop " + name, "", "(loop (br_if 0 (local.get 1))) ", Gets(carried), drops);
            yield return Plain("if " + name, $"(if {results} (local.get 1) (then {Gets(carried)}) (else {Gets(carried)})) {drops}");
        }

        // Exceptions: what is thrown and caught, and the searches emitted after the body. The payload has a value of
        // every type.
        string payload = string.Join(' ', Types);
        string tag = $"(tag $e (param {payload}))";
        string dropped = Times("drop ", Types.Length);
        yield return Plain("throw", $"(if (local.get 1) (then {Gets(Types)}(throw $e))) ", tag);
        yield return Plain("throw_ref", "(if (local.get 1) (then (throw_ref (ref.null exn)))) ", tag);
        yield return Plain("call with a tag", "(call $first) ", tag);
        yield return Plain(
            "try_table",
            $"(block $h (result {payload}) (try_table (catch $e $h) (call $first)) {Gets(Types)}) {dropped}",
            tag);
        yield return Plain(
            "try_table references",
            $"(block $a (result exnref) (block $h (result {payload} exnref) (try_table (catch_ref $e $h) (catch_all_ref $a) (call $first)) unreachable) {dropped}drop ref.null exn) drop ",
            tag);
        yield return Plain("try_table clauses", $"(block $h (try_table {Times("(catch_all $h) ", 8)}(call $first))) ", tag);
        yield return Plain("try", $"(try (do (call $first)) (catch $e {dropped}) (catch_all)) ", tag);
        yield return Plain("rethrow", "(try (do (call $first)) (catch_all (if (local.get 1) (then (rethrow 1))))) ", tag);
        yield return Plain("delegate", "(try (do (try (do (call $first)) (delegate 0))) (catch_all)) ", tag);
        yield return ("loop in a handler", tag, "(if (local.get 1) (then (rethrow 2))) ",
            "(try (do (call $first)) (catch_all (loop (br_if 0 (local.get 1)) ", ")))");

        foreach (VectorInstruction vector in VectorTable.All)
        {
            yield return Vector(vector);
        }

        yield return ("vector operands", "", Get("v128"), "", "");

        // The function's own results, which every branch to its end carries.
        yield return ("return many", "", $"(br_if 1 (local.get 1)) {Times("nop ", 90)}", "", "");
        yield return ("operands", "", Get("f64"), "", "");
    }

    // One vector instruction, on operands from the locals and with whatever it has after its opcode.
    private static (string, string, string, string, string) Vector(VectorInstruction vector)
    {
        string operands = Gets(vector.Parameters.ToArray().Select(t => t.ToString()));
        string immediates = vector.Shape switch
        {
            VectorShape.Extract or VectorShape.Replace or VectorShape.LoadLane or VectorShape.StoreLane => " 1",
            VectorShape.Shuffle => " 0 17 2 19 4 21 6 23 8 25 10 27 12 29 14 31",
            VectorShape.Const => " i64x2 0x7ff8000000000001 -1",
            _ => "",
        };
        string set = vector.Result == default ? "" : Set(vector.Result.ToString());
        return (vector.Name, "", $"{operands}{vector.Name}{immediates} {set}", "", "");
    }

    private static string Module(string name, string fields, string body)
    {
        string results = name == "return many" ? string.Join(' ', Enumerable.Repeat("f32 f64 funcref", 8)) : "i32";
        if (name == "return many")
        {
            string all = string.Concat(Enumerable.Repeat(Gets(["f32", "f64", "funcref"]), 8));
            body = $"{all}{body}{Times("drop ", 24)}";
        }

        string last = name == "return many" ? "unreachable" : "local.get 1";
        return $"(module (memory 1) (func $first) {fields} (func (export \"f\") (param i32) (result {results}) (local {string.Join(' ', Types)}) (if (local.get 0) (then {body})) {last}))";
    }

    /// <summary>Compiles every case, and writes its name and the bound on its frame, in the order compiled.</summary>
    public static void Run(TextWriter output)
    {
        foreach ((string name, string fields, string once, string before, string after) in Shapes())
        {
            // One size more for what a review found nearest its bound.
            int[] counts = name == "i32x4.trunc_sat_f64x2_s_zero" ? [1500, 880, 300, 40] : [1500, 300, 40];
            foreach (int count in counts)
            {
                // As many operands as a frame has room for. The nops add to the function's size, which the IL of a
                // call with little to pass would otherwise outgrow.
                string body = name.EndsWith("operands", StringComparison.Ordinal)
                    ? Times(once, count / 4) + Times("drop ", count / 4)
                    : before + Times(once + "nop nop nop nop ", count) + after;
                Compile(output, $"{name} x{count}", Module(name, fields, body), loop: -1);
                if (name.StartsWith("loop", StringComparison.Ordinal))
                {
                    Compile(output, $"{name} x{count} from a loop", Module(name, fields, body), loop: 0);
                }
            }
        }
    }

    private static void Compile(TextWriter output, string name, string text, int loop)
    {
        WasmModule module = WasmModule.Compile(WasmText.ToBinary(text));
        int function = module.Data.FunctionTypes.Length - 1;
        CompiledBody? body = IlCompiler.Compile(module.Data, function, Translator.Translate(module.Data, function), loop);
        int bound = body is null ? 0 : body.StackBytes / IlCompiler.StackFactor;
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{bound}\t{name}"));
    }
}

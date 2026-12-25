using System.Globalization;
using RecursiveAI.OneWasm.Runtime.Compiled;
using RecursiveAI.OneWasm.Runtime.Interpreter;
using RecursiveAI.OneWasm.Text;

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
    private static readonly string[] Types = ["i32", "i64", "f32", "f64", "funcref", "externref"];

    private static string Get(string type) => $"(local.get {Array.IndexOf(Types, type) + 1}) ";

    private static string Set(string type) => $"(local.set {Array.IndexOf(Types, type) + 1}) ";

    private static string Gets(IEnumerable<string> types) => string.Concat(types.Select(Get));

    private static string Times(string text, int count) => string.Concat(Enumerable.Repeat(text, count));

    // Name, one repetition, and what goes around them all. What they refer to is in Fields.
    private static IEnumerable<(string Name, string Once, string Before, string After)> Shapes()
    {
        (string, string, string, string) Plain(string name, string once) => (name, once, "", "");
        (string, string, string, string) Operation(string name, string result, params string[] operands) =>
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
            yield return Plain($"global {t}", $"(global.set $g_{t} (global.get $g_{t})) ");
            yield return Plain($"select {t}", $"{Get(t)}{Get(t)}(local.get 1) (select (result {t})) {Set(t)}");
        }

        yield return Plain("ref", "(local.set 5 (ref.func 0)) (local.set 1 (ref.is_null (local.get 5))) (local.set 5 (ref.null func)) ");
        yield return Plain("table.get", $"(table.get 0 (local.get 1)) {Set("funcref")}");
        yield return Plain("table.set", "(table.set 0 (local.get 1) (local.get 5)) ");
        yield return Plain("table.size", "table.size 0 local.set 1 ");
        yield return Plain("table.grow", "(table.grow 0 (local.get 5) (local.get 1)) local.set 1 ");
        yield return Plain("table.fill", "(table.fill 0 (local.get 1) (local.get 5) (local.get 1)) ");
        yield return Plain("table.copy", "(table.copy (local.get 1) (local.get 1) (local.get 1)) ");
        yield return Plain("table.init", "(table.init 0 0 (local.get 1) (local.get 1) (local.get 1)) ");
        yield return Plain("elem.drop", "elem.drop 0 ");
        yield return Plain("memory.size", "memory.size local.set 1 ");
        yield return Plain("memory.grow", "(memory.grow (local.get 1)) local.set 1 ");
        yield return Plain("memory.copy", "(memory.copy (local.get 1) (local.get 1) (local.get 1)) ");
        yield return Plain("memory.fill", "(memory.fill (local.get 1) (local.get 1) (local.get 1)) ");
        yield return Plain("memory.init", "(memory.init 0 (local.get 1) (local.get 1) (local.get 1)) ");
        yield return Plain("data.drop", "data.drop 0 ");
        yield return Plain("unreachable", "(if (local.get 1) (then unreachable)) ");

        foreach ((string name, string[] passed, string[] results) in Signatures)
        {
            string drops = Times("drop ", results.Length);
            yield return Plain($"call {name}", $"{Gets(passed)}(call $g_{name}) {drops}");
            yield return Plain($"call_indirect {name}", $"{Gets(passed)}(call_indirect (type $t_{name}) (local.get 1)) {drops}");
        }

        // Switches, whose targets the .NET compiler cannot fold into one another: a default alone, the costliest by
        // far for what is emitted, and several that differ.
        yield return Plain("switch default", "(block (br_table 0 (local.get 1))) ");
        yield return Plain("switch two", "(block (block (br_table 0 1 (local.get 1))) (local.set 1 (i32.const 0))) ");
        yield return Plain("switch many", $"{Times("(block ", 9)}(br_table 0 1 2 3 4 5 6 7 8 (local.get 1)) {Times(") (local.set 1 (i32.const 0)) ", 9)}");
        yield return Plain("switch loop", "(block (loop (br_table 0 1 (local.get 1)))) ");

        // Values carried by branches, out of blocks and around loops.
        foreach ((string name, string[] carried) in ((string, string[])[])[("few", ["f32", "f64"]), ("many", [.. Times("ifdr", 5).Select(c => c switch { 'i' => "i32", 'f' => "f32", 'd' => "f64", _ => "funcref" })])])
        {
            string results = $"(result {string.Join(' ', carried)})";
            string drops = Times("drop ", carried.Length);
            yield return ("br_if " + name, "(br_if 0 (local.get 1)) ", $"(block {results} i32.const 0 {Gets(carried)}", $"(br 0)) {drops}");
            yield return Plain("br_table " + name, $"(block {results} i32.const 0 {Gets(carried)}(br_table 0 0 0 (local.get 1))) {drops}");
            yield return Plain("block " + name, $"{Gets(carried)}(block (param {string.Join(' ', carried)}) {results}) {drops}");
            yield return ("loop " + name, "(loop (br_if 0 (local.get 1))) ", Gets(carried), drops);
            yield return Plain("if " + name, $"(if {results} (local.get 1) (then {Gets(carried)}) (else {Gets(carried)})) {drops}");
        }

        // The function's own results, which every branch to its end carries.
        yield return Plain("return many", $"(br_if 1 (local.get 1)) {Times("nop ", 90)}");
        yield return Plain("operands", Get("f64"));
    }

    // Calls by what is passed and returned: the last three have no direct method.
    private static (string Name, string[] Passed, string[] Results)[] Signatures =>
    [
        Signature("none", 0, Types, []), Signature("one", 1, Types, ["f32"]), Signature("mixed", 13, Types, ["f64"]),
        Signature("floats", 13, ["f32", "f64"], ["i32"]), Signature("wide", 50, ["funcref", "externref"], []),
        Signature("numbers", 50, ["i32", "i64", "f32", "f64"], []),
        Signature("results", 0, Types, ["f32", "f64", "funcref", "f32", "f64", "i64"]),
    ];

    // Stacks of so many operands, and so many repetitions, that the mixed cases choose among.
    private static readonly int[] Depths = [0, 0, 100, 170, 300];
    private static readonly int[] Repetitions = [50, 300, 1000, 2500];

    // So many parameters, of these types in turn.
    private static (string Name, string[] Passed, string[] Results) Signature(string name, int parameters, string[] from, string[] results) =>
        (name, [.. Enumerable.Range(0, parameters).Select(i => from[i % from.Length])], results);

    // Everything any shape refers to.
    private static string Fields()
    {
        var fields = new System.Text.StringBuilder("(memory 1) (data \"x\") (table 4 funcref) (elem func 0) (elem declare func 0) (func $first) ");
        foreach (string t in Types)
        {
            string zero = t == "funcref" ? "ref.null func" : t == "externref" ? "ref.null extern" : $"{t}.const 0";
            fields.Append(CultureInfo.InvariantCulture, $"(global $g_{t} (mut {t}) ({zero})) ");
        }

        foreach ((string name, string[] passed, string[] results) in Signatures)
        {
            fields.Append(CultureInfo.InvariantCulture, $"(type $t_{name} (func (param {string.Join(' ', passed)}) (result {string.Join(' ', results)}))) (func $g_{name} (type $t_{name}) unreachable) ");
        }

        return fields.ToString();
    }

    // Besides one of each type, the function has so many f32 locals, all alive around any loop.
    private static string Module(string results, string body, string last) =>
        $"(module {Fields()}(func (export \"f\") (param i32) (result {results}) (local {string.Join(' ', Types)} {Times("f32 ", 23)}) (if (local.get 0) (then {body})) {last}))";

    private static string Module(string name, string body)
    {
        if (name != "return many")
        {
            return Module("i32", body, "local.get 1");
        }

        // The function's own results, hundreds of them, which every branch to its end carries.
        string[] results = [.. Enumerable.Range(0, 300).Select(i => Types[i % 3 + 2])];
        return Module(string.Join(' ', results), $"{Gets(results)}{body}{Times("drop ", results.Length)}", "unreachable");
    }

    /// <summary>
    /// Compiles every case, and writes the two figures for its frame and its name, in the order compiled.
    /// </summary>
    public static void Run(TextWriter output)
    {
        (string Name, string Once, string Before, string After)[] shapes = [.. Shapes()];
        foreach ((string name, string once, string before, string after) in shapes)
        {
            // Past 1500 only switches, which need the .NET compiler's unoptimised mode to show their cost.
            foreach (int count in name.StartsWith("switch", StringComparison.Ordinal) ? (int[])[2500, 1500, 300, 40, 5] : [1500, 300, 40, 5])
            {
                // As many operands as a frame has room for. The nops add to the function's size, which the IL of a
                // call with little to pass would otherwise outgrow. Each of the returns carries hundreds of values.
                string body = name == "operands" ? Times(once, count / 4) + Times("drop ", count / 4)
                    : before + Times(once + "nop nop nop nop ", name == "return many" ? count / 30 : count) + after;
                Compile(output, $"{name} x{count}", Module(name, body), loop: -1);
                if (name.StartsWith("loop", StringComparison.Ordinal))
                {
                    Compile(output, $"{name} x{count} from a loop", Module(name, body), loop: 0);
                }
            }
        }

        // The largest real frame found: thousands of operand locals in the same few slots, a stack of each type in
        // turn, and then many switches. At the larger count it is past the limit and stays interpreted.
        string deep = string.Concat(Types.Select(t => Times(Get(t), 460) + Times("drop ", 460)));
        foreach (int count in (int[])[3000, 1500])
        {
            Compile(output, $"deep switches x{count}", Module("deep", deep + Times("(block (br_table 0 (local.get 1))) ", count)), loop: -1);
        }

        Mix(output, shapes, seeds: 60);
    }

    // Shapes nobody thought of: a few of the above at random, repeated in any order, sometimes after stacks of each
    // type that use up the locals the .NET compiler tracks, sometimes in a loop. ONEWASM_FRAME_SEEDS=from,to runs
    // other seeds than the test's own.
    private static void Mix(TextWriter output, (string Name, string Once, string Before, string After)[] shapes, int seeds)
    {
        int from = 0;
        if (Environment.GetEnvironmentVariable("ONEWASM_FRAME_SEEDS") is { Length: > 0 } range)
        {
            string[] parts = range.Split(',');
            from = int.Parse(parts[0], CultureInfo.InvariantCulture);
            seeds = int.Parse(parts[1], CultureInfo.InvariantCulture) - from;
        }

        shapes = [.. shapes.Where(s => s.Name is not ("operands" or "return many"))];
        var switches = shapes.Where(s => s.Name.StartsWith("switch", StringComparison.Ordinal)).ToArray();
        for (int seed = from; seed < from + seeds; seed++)
        {
            var random = new Random(seed);
            var picked = new (string Name, string Once, string Before, string After)[1 + random.Next(5)];
            for (int i = 0; i < picked.Length; i++)
            {
                var among = random.Next(4) == 0 ? switches : shapes;
                picked[i] = among[random.Next(among.Length)];
            }

            int depth = Depths[random.Next(Depths.Length)];
            string tracked = string.Concat(Types.Select(t => Times(Get(t), depth) + Times("drop ", depth)));
            bool loop = random.Next(3) == 0;
            string[] once = [.. Enumerable.Range(0, Repetitions[random.Next(Repetitions.Length)])
                .Select(_ => picked[random.Next(picked.Length)])
                .Select(s => $"{s.Before}{s.Once}{s.After}nop nop ")];

            // Fewer, until it is small enough to be compiled.
            for (int count = once.Length; count > 0; count /= 2)
            {
                string body = tracked + string.Concat(once.Take(count));
                string text = Module("mix", loop ? $"(loop {body}(br_if 0 (local.get 0)))" : body);
                if (Compile(output, $"mix {seed} x{count}", text, loop: -1))
                {
                    if (loop)
                    {
                        Compile(output, $"mix {seed} x{count} from a loop", text, loop: 0);
                    }

                    break;
                }
            }
        }
    }

    private static bool Compile(TextWriter output, string name, string text, int loop)
    {
        WasmModule module = WasmModule.Compile(WasmText.ToBinary(text));
        int function = module.Data.FunctionTypes.Length - 1;
        CompiledBody? body = IlCompiler.Compile(module.Data, function, Translator.Translate(module.Data, function), loop);
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{body?.SimpleFigure ?? 0}\t{body?.FrameBound ?? 0}\t{name}"));
        return body is not null;
    }
}

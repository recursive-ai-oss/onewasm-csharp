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
        foreach ((string name, string[] carried) in ((string, string[])[])[("few", ["f32", "f64"]), ("many", [.. Times("ifdr", 5).Select(c => c switch { 'i' => "i32", 'f' => "f32", 'd' => "f64", _ => "funcref" })]), ("vectors", ["v128", "i32", "v128", "v128"])])
        {
            string results = $"(result {string.Join(' ', carried)})";
            string drops = Times("drop ", carried.Length);
            yield return ("br_if " + name, "(br_if 0 (local.get 1)) ", $"(block {results} i32.const 0 {Gets(carried)}", $"(br 0)) {drops}");
            yield return Plain("br_table " + name, $"(block {results} i32.const 0 {Gets(carried)}(br_table 0 0 0 (local.get 1))) {drops}");
            yield return Plain("block " + name, $"{Gets(carried)}(block (param {string.Join(' ', carried)}) {results}) {drops}");
            yield return ("loop " + name, "(loop (br_if 0 (local.get 1))) ", Gets(carried), drops);
            yield return Plain("if " + name, $"(if {results} (local.get 1) (then {Gets(carried)}) (else {Gets(carried)})) {drops}");
        }

        // Exceptions: what is thrown and caught, and the searches emitted after the body. The payload has a value of
        // every type.
        string payload = string.Join(' ', Types);
        string dropped = Times("drop ", Types.Length);
        yield return Plain("throw", $"(if (local.get 1) (then {Gets(Types)}(throw $e))) ");
        yield return Plain("throw_ref", "(if (local.get 1) (then (throw_ref (ref.null exn)))) ");
        yield return Plain("call with a tag", "(call $first) ");
        yield return Plain(
            "try_table",
            $"(block $h (result {payload}) (try_table (catch $e $h) (call $first)) {Gets(Types)}) {dropped}");
        yield return Plain(
            "try_table references",
            $"(block $a (result exnref) (block $h (result {payload} exnref) (try_table (catch_ref $e $h) (catch_all_ref $a) (call $first)) unreachable) {dropped}drop ref.null exn) drop ");
        yield return Plain("try_table clauses", $"(block $h (try_table {Times("(catch_all $h) ", 8)}(call $first))) ");
        yield return Plain("try", $"(try (do (call $first)) (catch $e {dropped}) (catch_all)) ");
        yield return Plain("rethrow", "(try (do (call $first)) (catch_all (if (local.get 1) (then (rethrow 1))))) ");
        yield return Plain("delegate", "(try (do (try (do (call $first)) (delegate 0))) (catch_all)) ");
        yield return ("loop in a handler", "(if (local.get 1) (then (rethrow 2))) ",
            "(try (do (call $first)) (catch_all (loop (br_if 0 (local.get 1)) ", ")))");

        foreach (VectorInstruction vector in VectorTable.All)
        {
            yield return Vector(vector);
        }

        yield return Plain("vector operands", Get("v128"));

        // The function's own results, which every branch to its end carries.
        yield return Plain("return many", $"(br_if 1 (local.get 1)) {Times("nop ", 90)}");
        yield return Plain("operands", Get("f64"));
    }

    // One vector instruction, on operands from the locals and with whatever it has after its opcode.
    private static (string, string, string, string) Vector(VectorInstruction vector)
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
        return (vector.Name, $"{operands}{vector.Name}{immediates} {set}", "", "");
    }

    // Calls by what is passed and returned: "wide", "numbers", "many-vectors" and "results" have no direct method.
    private static (string Name, string[] Passed, string[] Results)[] Signatures =>
    [
        Signature("none", 0, Types, []), Signature("one", 1, Types, ["f32"]), Signature("mixed", 13, Types, ["f64"]),
        Signature("floats", 13, ["f32", "f64"], ["i32"]), Signature("wide", 50, ["funcref", "externref"], []),
        Signature("numbers", 50, ["i32", "i64", "f32", "f64"], []),
        Signature("vectors", 13, ["v128"], ["v128"]), Signature("many-vectors", 20, ["v128"], ["v128", "i32", "v128"]),
        Signature("results", 0, Types, ["f32", "f64", "funcref", "f32", "f64", "i64"]),
    ];

    // Stacks of so many operands, and so many repetitions, that the mixed cases choose among.
    private static readonly int[] Depths = [0, 0, 100, 170, 300];
    private static readonly int[] Repetitions = [50, 300, 1000, 2500];

    // So many parameters, of these types in turn.
    private static (string Name, string[] Passed, string[] Results) Signature(string name, int parameters, string[] from, string[] results) =>
        (name, [.. Enumerable.Range(0, parameters).Select(i => from[i % from.Length])], results);

    // Everything any shape refers to. A module with a tag is compiled to look after each call for what was raised.
    private static string Fields(bool tagged)
    {
        var fields = new System.Text.StringBuilder("(memory 1) (data \"x\") (table 4 funcref) (elem func 0) (elem declare func 0) (func $first) ");
        foreach (string t in Types)
        {
            string zero = t == "funcref" ? "ref.null func" : t == "externref" ? "ref.null extern"
                : t == "v128" ? "v128.const i64x2 0 0" : $"{t}.const 0";
            fields.Append(CultureInfo.InvariantCulture, $"(global $g_{t} (mut {t}) ({zero})) ");
        }

        foreach ((string name, string[] passed, string[] results) in Signatures)
        {
            fields.Append(CultureInfo.InvariantCulture, $"(type $t_{name} (func (param {string.Join(' ', passed)}) (result {string.Join(' ', results)}))) (func $g_{name} (type $t_{name}) unreachable) ");
        }

        if (tagged)
        {
            // The payload has a value of every type.
            fields.Append(CultureInfo.InvariantCulture, $"(tag $e (param {string.Join(' ', Types)})) ");
        }

        return fields.ToString();
    }

    // Besides one of each type, the function has so many f32 locals, all alive around any loop.
    private static string Module(string results, string body, string last, bool tagged) =>
        $"(module {Fields(tagged)}(func (export \"f\") (param i32) (result {results}) (local {string.Join(' ', Types)} {Times("f32 ", 23)}) (if (local.get 0) (then {body})) {last}))";

    private static string Module(string name, string body, bool tagged = false)
    {
        tagged |= name.Contains("tag", StringComparison.Ordinal) || body.Contains("(throw", StringComparison.Ordinal)
            || body.Contains("(try", StringComparison.Ordinal);
        if (name != "return many")
        {
            return Module("i32", body, "local.get 1", tagged);
        }

        // The function's own results, hundreds of them, which every branch to its end carries.
        string[] results = [.. Enumerable.Range(0, 300).Select(i => Types[i % 3 + 2])];
        return Module(string.Join(' ', results), $"{Gets(results)}{body}{Times("drop ", results.Length)}", "unreachable", tagged);
    }

    /// <summary>
    /// Compiles every case, and writes the two figures for its frame and its name, in the order compiled.
    /// </summary>
    public static void Run(TextWriter output)
    {
        // The huge functions here are mostly loads, which alone would be left interpreted.
        IlCompiler.UnoptimisedWithoutCalls = true;

        if (Environment.GetEnvironmentVariable(Variable) is { } specification && specification.StartsWith(Recursion, StringComparison.Ordinal))
        {
            RunRecursion(output, specification.Split(' '));
            return;
        }

        if (Environment.GetEnvironmentVariable(Variable) == Huge)
        {
            RunHuge(output);
            return;
        }

        (string Name, string Once, string Before, string After)[] shapes = [.. Shapes()];
        foreach ((string name, string once, string before, string after) in shapes)
        {
            // Past 1500 only switches, which need the .NET compiler's unoptimised mode to show their cost.
            // The one size more is where a vector computation came nearest its bound.
            int[] counts = name.StartsWith("switch", StringComparison.Ordinal) ? [2500, 1500, 300, 40, 5]
                : name == "i32x4.trunc_sat_f64x2_s_zero" ? [1500, 880, 300, 40, 5]
                : [1500, 300, 40, 5];
            foreach (int count in counts)
            {
                // As many operands as a frame has room for. The nops add to the function's size, which the IL of a
                // call with little to pass would otherwise outgrow. Each of the returns carries hundreds of values.
                string body = name.EndsWith("operands", StringComparison.Ordinal) ? Times(once, count / 4) + Times("drop ", count / 4)
                    : before + Times(once + "nop nop nop nop ", name == "return many" ? count / 30 : count) + after;
                Compile(output, $"{name} x{count}", Module(name, body), loop: -1);
                if (name.StartsWith("loop", StringComparison.Ordinal))
                {
                    Compile(output, $"{name} x{count} from a loop", Module(name, body), loop: 0);
                }
            }
        }

        // The largest real frame found: thousands of operand locals in the same few slots, a stack of each type in
        // turn, and then many switches. At the larger counts it is past the limit and stays interpreted. A vector's
        // locals weigh more, so fewer of the stacks with vectors fit.
        foreach ((string name, string[] stacked) in ((string, string[])[])[("deep", Types[..^1]), ("deep-vector", Types)])
        {
            // A vector takes two of the frame's slots, so its stack is half as deep.
            string deep = string.Concat(stacked.Select(t => (Type: t, Depth: t == "v128" ? 230 : 460))
                .Select(s => Times(Get(s.Type), s.Depth) + Times("drop ", s.Depth)));
            foreach (int count in (int[])[3000, 1500, 700, 300])
            {
                Compile(output, $"{name} switches x{count}", Module(name, deep + Times("(block (br_table 0 (local.get 1))) ", count)), loop: -1);
            }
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

        shapes = [.. shapes.Where(s => !s.Name.EndsWith("operands", StringComparison.Ordinal) && s.Name != "return many")];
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
                string text = Module("mix", loop ? $"(loop {body}(br_if 0 (local.get 0)))" : body, tagged: seed % 2 == 0);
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

    /// <summary>The value of <see cref="Variable"/> that asks for the functions too large to be optimised.</summary>
    public const string Huge = "huge";

    // Loads whose results are dropped: enough to take a function past what the .NET compiler optimises, and its frame
    // past the bound for optimised code, so that the one for unoptimised code decides.
    private static readonly string Padding = Times("(drop (i32.load (local.get 1))) ", 3000);

    // What makes temporaries, stacks values, branches or calls, many times over, in a function too large to be
    // optimised. Of the plain computations a few stand for all: they are alike to what the frame is bounded by.
    private static void RunHuge(TextWriter output)
    {
        string[] kinds =
        [
            "call", "br_", "block ", "loop ", "if ", "switch", "memory.", "table.", "elem.", "data.", "throw", "try",
            "rethrow", "delegate", "global ", "select ", "ref", "nan", "unreachable", "i32.load", "i64.store",
            "f64.load", "i32.div_u", "i64.rotl", "f32.reinterpret", "vector operands", "v128.", "i8x16.shuffle",
            "i8x16.splat", "f64x2.extract_lane", "f32x4.replace_lane", "i32x4.trunc_sat_f64x2_s_zero",
        ];
        foreach ((string name, string once, string before, string after) in Shapes()
            .Where(s => kinds.Any(k => s.Name.StartsWith(k, StringComparison.Ordinal))))
        {
            // Fewer, until both the body and the frame are within their limits.
            foreach (int count in (int[])[1000, 200, 40])
            {
                // What only pushes is dropped again.
                string repeated = name.EndsWith("operands", StringComparison.Ordinal)
                    ? Times(once, count) + Times("drop ", count)
                    : before + Times(once, count) + after;
                string text = Module(name, Padding + repeated);
                if (Compile(output, $"{name} x{count}", text, loop: -1))
                {
                    if (name.StartsWith("loop", StringComparison.Ordinal))
                    {
                        Compile(output, $"{name} x{count} from a loop", text, loop: 0);
                    }

                    break;
                }
            }
        }

        // Every kind of value stacked deep, then switches: many locals and many temporaries at once.
        string deep = string.Concat(Types.Select(t => Times(Get(t), 30) + Times("drop ", 30)));
        Compile(output, "deep x800", Module("deep", Padding + deep + Times("(block (br_table 0 (local.get 1))) ", 800)), loop: -1);
    }

    /// <summary>
    /// The start of a value of <see cref="Variable"/> that asks for deep recursion through a huge function:
    /// then "wasm" or "host", by what the function calls to come back, the vector computations in it, the tier and the
    /// thread's stack in KB.
    /// </summary>
    public const string Recursion = "recursion";

    private static void RunRecursion(TextWriter output, string[] parts)
    {
        bool host = parts[1] == "host";
        int vectors = int.Parse(parts[2], CultureInfo.InvariantCulture);
        var mode = Enum.Parse<WasmExecutionMode>(parts[3]);
        int kilobytes = int.Parse(parts[4], CultureInfo.InvariantCulture);
        string vector = Times("(local.set 2 (f32x4.add (local.get 2) (local.get 2))) ", vectors);
        string text = $"""
            (module
              (import "h" "again" (func $again (param i32) (result i32)))
              (global $never (mut i32) (i32.const 0))
              (memory 1)
              (func $r (export "r") (param i32) (result i32) (local i32 v128)
                (if (global.get $never) (then {Padding}{vector}))
                (if (result i32) (local.get 0)
                  (then (i32.add (call {(host ? "$again" : "$r")} (i32.sub (local.get 0) (i32.const 1))) (i32.const 1)))
                  (else (i32.const 7)))))
            """;
        var thread = new Thread(() => output.Write(Recurse()), kilobytes * 1024);
        thread.Start();
        thread.Join();

        string Recurse()
        {
            var store = new WasmStore { ExecutionMode = mode };
            WasmInstance? instance = null;
            var imports = new WasmImports().Add("h", "again", store.CreateFunction(
                (int n) => instance!.GetFunction("r").Invoke(n)[0].AsInt32()));
            try
            {
                instance = store.Instantiate(WasmModule.Compile(WasmText.ToBinary(text)), imports);
                int result = instance.GetFunction("r").Invoke(host ? 100 : 20000)[0].AsInt32();
                var compiled = instance.Functions[^1].Compiled;
                return $"{result} {(compiled is null ? "interpreted" : compiled.Unoptimised ? "unoptimised" : "optimised")}";
            }
            catch (WasmLimitException error)
            {
                return $"limit {error.Kind}";
            }
        }
    }

    private static bool Compile(TextWriter output, string name, string text, int loop)
    {
        WasmModule module = WasmModule.Compile(WasmText.ToBinary(text));
        int function = module.Data.FunctionTypes.Length - 1;
        CompiledBody? body = IlCompiler.Compile(module.Data, function, Translator.Translate(module.Data, function), loop);
        string mode = body is { Unoptimised: true } ? "unoptimised" : "optimised";
        output.WriteLine(string.Create(
            CultureInfo.InvariantCulture, $"{body?.SimpleFigure ?? 0}\t{body?.FrameBound ?? 0}\t{name}\t{mode}"));
        return body is not null;
    }
}

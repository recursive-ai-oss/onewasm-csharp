using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using RecursiveAI.OneWasm.Text;

namespace RecursiveAI.OneWasm.Tests.Compiled;

/// <summary>
/// Deep recursion through functions whose compiled frames are as large as a module can make them. A stack overflow
/// ends the process, so each case runs in one of its own: this assembly, started again with a startup hook.
/// </summary>
internal static class StackCases
{
    public const string Variable = "ONEWASM_STACK_CASE";

    // What makes each shape's frame large, in code that is never run.
    private static string Body(string shape, int count)
    {
        string Times(string text, int n) => string.Concat(Enumerable.Repeat(text + " ", n));
        return shape switch
        {
            // Each branch to the function's end stores every result.
            "returns" => Times("local.get 4", 500) + Times("local.get 0 br_if 1", count) + "unreachable",
            // The same through a table, each target its own copy, and the moves of values to a block's end.
            "brtable-returns" => Times("local.get 4", 500) + "local.get 0 br_table " + Times("1", count) + "1",
            "brtable-moves" => $"(block (result {Times("f64", 200)}) i32.const 0 {Times("local.get 4", 200)} local.get 0 "
                + $"br_table {Times("0", count)} 0) unreachable",
            "calls" => Times("call $leaf nop nop", count),
            // Sites where the recursive function calls itself, and loops, each with its own way out of line.
            "sites" => Times("(drop (call $r (i32.const 0)))", count),
            "loops" => Times("(loop (br_if 0 (global.get $never)))", count),
            "floats" => Times("(drop (call $id (local.get 1) (local.get 2) (local.get 3) (local.get 4)))", count),
            "indirect" => Times(
                "(drop (call_indirect (param i32) (result i32) (local.get 1) (i32.const 0))) "
                + "(drop (call_indirect (param f32 f64) (result f32) (local.get 3) (local.get 4) (i32.const 1))) "
                + "(call_indirect (param f64 f32 i64) (local.get 4) (local.get 3) (local.get 2) (i32.const 2))", count),
            "params" => Times(Times("local.get 4", 100) + Times("local.get 3", 100) + "call $many", count),
            "results" => Times("call $multi" + Times(" drop", 400), count),
            "locals" => Times(
                string.Concat(Enumerable.Range(5, 490).Select(i => $"local.get {1 + (i % 4)} local.set {i} "))
                + string.Concat(Enumerable.Range(5, 490).Select(i => $"local.get {i} local.set {1 + (i % 4)} ")) + "call $leaf", count),
            "stack" => Times(Times("local.get 3", 450) + "call $leaf" + Times(" drop", 450), count),
            "globals" => Times("(global.set $f (global.get $f)) (global.set $d (global.get $d))", count),
            "loads" => Times("(local.set 4 (f64.load (local.get 0))) (local.set 3 (f32.load (local.get 0)))", count),
            // A temporary for each switch, in a frame with little else.
            "switches" or "window" => Times("(block (br_table 0 (local.get 0)))", count),
            // Vectors, which are twice the size of anything else in a frame. Locals 5 and up are vectors.
            "vector-locals" => Times(
                string.Concat(Enumerable.Range(5, 200).Select(i => $"local.get {i} local.set {5 + ((i - 4) % 200)} ")) + "call $leaf",
                count),
            "vector-stack" => Times(Times("local.get 5", 240) + "call $leaf" + Times(" drop", 240), count),
            "vector-loops" => Times("(loop (br_if 0 (global.get $never)))", count),
            "vector-moves" => $"(block (result {Times("v128", 100)}) i32.const 0 {Times("local.get 5", 100)} local.get 0 "
                + $"br_table {Times("0", count)} 0) unreachable",
            "vector-params" => Times(Times("local.get 5", 13) + "call $vectors " + Times("local.get 6", 100) + "call $more", count),
            "vector-ops" => Times(
                "(local.set 5 (i8x16.shuffle 0 17 2 19 4 21 6 23 8 25 10 27 12 29 14 31 (local.get 6) (local.get 7))) "
                + "(local.set 6 (f32x4.pmin (local.get 5) (v128.load (local.get 0)))) "
                + "(local.set 7 (f32x4.replace_lane 1 (local.get 6) (local.get 3))) "
                + "(v128.store (local.get 0) (i16x8.q15mulr_sat_s (local.get 7) (local.get 5))) call $leaf", count),
            // Exceptions: handlers around calls, clauses that take a value of each type, handlers that rethrow and so
            // keep what they caught, and vectors used inside a try.
            "try-calls" or "try-slow" => Times("(block $h (try_table (catch_all $h) (drop (call $r (i32.const 0)))))", count),
            "try-handlers" => Times(
                "(block $h (result f64 f32 i64 v128) (try_table (catch $t $h) (call $leaf)) unreachable) drop drop drop drop",
                count),
            "try-rethrows" => Times("(try (do (call $leaf)) (catch_all (rethrow 0)))", count),
            "try-vectors" => Times(
                "(block $h (try_table (catch_all $h) (local.set 5 (v128.load (local.get 0))) "
                + "(local.set 6 (f32x4.add (local.get 5) (local.get 7))) (call $leaf)))", count),
            _ => throw new ArgumentException(shape),
        };
    }

    // host: every level goes out to a host function, which calls the module again. trap: the deepest level traps.
    // thrown: the deepest level throws, and every level passes it on until the export catches it.
    private static string Module(string shape, int count, bool host, bool trap, bool thrown)
    {
        string Times(string text, int n) => string.Concat(Enumerable.Repeat(text + " ", n));
        bool wide = shape.EndsWith("returns", StringComparison.Ordinal);
        string results = wide ? Times("f64", 500) : "i32";
        string locals = "i32 i64 f32 f64" + (shape == "loops" ? " " + Times("f32", 19) : "")
            + (shape == "locals" ? string.Concat(Enumerable.Range(5, 490).Select(i => (i % 4) switch { 0 => " i32", 1 => " i64", 2 => " f32", _ => " f64" })) : "");

        bool raises = thrown || shape.StartsWith("try-", StringComparison.Ordinal);
        if (shape.StartsWith("vector-", StringComparison.Ordinal) || shape == "try-vectors")
        {
            locals += " " + Times("v128", shape == "vector-locals" ? 200 : shape == "vector-loops" ? 20 : 3);
        }

        // Padding, so that a short function may still become much code.
        string body = Body(shape, count) + (wide ? Times(" nop", 9000) : "");
        string next = "(i32.sub (local.get 0) (i32.const 1))";
        string again = host ? $"(call $again {next})" : $"(call $r {next})";
        if (wide && host)
        {
            again = $"(drop {again}) {Times("local.get 4", 500)}";
        }

        // Without a direct method the call goes through the store, which in a module with tags catches what the host
        // or other code throws.
        if (shape == "try-slow" && !host)
        {
            again = $"(call $slow {next} {Times("(i32.const 0)", 13)})";
        }

        if (thrown)
        {
            again = $"(try (result i32) (do {again}) (catch_all (rethrow 0)))";
        }

        string bottom = thrown ? "(throw $t (f64.const 1) (f32.const 2) (i64.const 3) (v128.const i64x2 4 5))"
            : trap ? "unreachable" : wide ? Times("local.get 4", 500) : "(call $bottom (i32.const 0))";
        string tag = raises ? "(tag $t (param f64 f32 i64 v128))" : "";
        string slow = shape == "try-slow"
            ? $"(func $slow (param {Times("i32", 14)}) (result i32) (call $r (local.get 0)))"
            : "";
        string call = "(call $r (local.get 0))";
        if (thrown)
        {
            call = $"(try (result i32) (do {call}) (catch_all (i32.const 7)))";
        }
        // The function at the bottom is as large, and is compiled there, deep in the recursion.
        string last = wide
            ? ""
            : $"(func $bottom (param i32) (result i32) (local {locals}) (if (global.get $never) (then {body})) (i32.const 7))";
        return $"""
            (module
              (import "h" "again" (func $again (param i32) (result i32)))
              (global $never (mut i32) (i32.const 0))
              (global $f (mut f32) (f32.const 0))
              (global $d (mut f64) (f64.const 0))
              (memory 1)
              {tag}
              {slow}
              (table 3 funcref)
              (elem (i32.const 0) $one $two $three)
              (func $leaf)
              (func $one (param i32) (result i32) local.get 0)
              (func $two (param f32 f64) (result f32) local.get 0)
              (func $three (param f64 f32 i64))
              (func $id (param i32 i64 f32 f64) (result i32) local.get 0)
              (func $many (param {Times("f64", 100)} {Times("f32", 100)}))
              (func $vectors (param {Times("v128", 13)}))
              (func $more (param {Times("v128", 100)}))
              (func $multi (result {Times("f32 f64", 200)}) {Times("f32.const 0 f64.const 0", 200)})
              {last}
              (func $r (param i32) (result {results}) (local {locals})
                (if (global.get $never) (then {body}))
                (if (result {results}) (local.get 0) (then {again}) (else {bottom})))
              (func (export "r") (param i32) (result i32) {call} {(wide ? Times("drop", 500) + "i32.const 7" : "")}))
            """;
    }

    /// <summary>Runs a case in this process and says how it ended.</summary>
    public static string Run(string specification)
    {
        string[] parts = specification.Split(' ');
        string shape = parts[0];
        int count = int.Parse(parts[1], CultureInfo.InvariantCulture);
        var mode = Enum.Parse<WasmExecutionMode>(parts[2]);
        int kilobytes = int.Parse(parts[3], CultureInfo.InvariantCulture);
        bool host = parts[4] == "host";
        bool trap = parts[5] == "trap";
        bool thrown = parts[5] == "throw";
        int depth = host ? 100 : 5000;
        string outcome = "";
        if (shape == "window")
        {
            return Window(count, mode, kilobytes);
        }

        if (shape is "reenter" or "alternate" or "tiers" or "huge")
        {
            return Returns(shape, count, mode, kilobytes);
        }

        var thread = new Thread(() => outcome = Recurse(), kilobytes * 1024);
        thread.Start();
        thread.Join();
        return outcome;

        string Recurse()
        {
            var store = new WasmStore { ExecutionMode = mode };
            WasmInstance? instance = null;
            var imports = new WasmImports().Add("h", "again", store.CreateFunction(
                (int n) => instance!.GetFunction("r").Invoke(n)[0].AsInt32()));
            try
            {
                instance = store.Instantiate(WasmModule.Compile(WasmText.ToBinary(Module(shape, count, host, trap, thrown))), imports);
                WasmFunction function = instance.GetFunction("r");
                if (mode == WasmExecutionMode.Auto)
                {
                    // Enough shallow calls that the recursive function is compiled before the deep one.
                    for (int i = 0; i < 600; i++)
                    {
                        function.Invoke(trap || thrown ? 1 : 0);
                    }
                }
            }
            catch (WasmTrapException) when (trap)
            {
            }
            catch (WasmLimitException error)
            {
                return $"limit {error.Kind}";
            }

            var waited = Stopwatch.StartNew();
            while (mode == WasmExecutionMode.Auto && store.Requests.Waiting > 0 && waited.Elapsed.TotalSeconds < 30)
            {
                Thread.Sleep(10);
            }

            try
            {
                int result = instance!.GetFunction("r").Invoke(depth)[0].AsInt32();

                // The entry's callee is the recursive function.
                bool compiled = instance.Functions[instance.Functions.Length - 2].Compiled is not null;
                return $"{result} {(compiled ? "compiled" : "interpreted")}";
            }
            catch (WasmTrapException error)
            {
                return $"trap {error.Kind}";
            }
            catch (WasmLimitException error)
            {
                return $"limit {error.Kind}";
            }
        }
    }

    // Recursion from many host depths and on several threads, of compiled functions that every so often go out to
    // the host, which calls in again further down (reenter), or into a function too large to compile, which calls
    // back (alternate), or that at every level (tiers). One store is used on thread after thread, smaller or larger than the one before, while
    // other stores of the same module run beside it. In "huge", every count-th level of a recursion of small frames
    // goes through a function too large to be optimised, after calls of it and of a large function that return at
    // once.
    private static string Returns(string shape, int count, WasmExecutionMode mode, int kilobytes)
    {
        string never = string.Concat(Enumerable.Repeat("(block (br_table 0 (local.get 0))) ", count));
        string larger = string.Concat(Enumerable.Repeat("(block (br_table 0 (local.get 0))) ", 3900));
        string next = "(i32.sub (local.get 0) (i32.const 1))";
        string away = shape == "reenter" ? $"(call $again {next})" : $"(call $large {next})";
        string deeper = $"(if (result i32) (i32.and (local.get 0) (i32.const 15)) (then (call $r {next})) (else {away}))";
        string others = "";
        if (shape == "tiers")
        {
            deeper = away;
        }

        if (shape == "huge")
        {
            never = "";
            larger = string.Concat(Enumerable.Repeat("(drop (i32.load (local.get 0))) (drop (call $leaf)) ", 1500));
            deeper = $"(if (result i32) (i32.and (local.get 0) (i32.const {count})) (then (call $r {next})) "
                + $"(else (drop (call $large (i32.const 0))) (call $mid) (call $large {next})))";
            others = "(memory 1) (func $leaf (result i32) (i32.const 0)) (func $mid (if (global.get $never) (then "
                + string.Concat(Enumerable.Repeat("(if (global.get $never) (then unreachable)) ", 426)) + ")))";
        }

        WasmModule module = WasmModule.Compile(WasmText.ToBinary($"""
            (module (import "h" "again" (func $again (param i32) (result i32))) (global $never (mut i32) (i32.const 0))
              (func $r (export "r") (param i32) (result i32)
                (if (global.get $never) (then {never}))
                (if (result i32) (i32.eqz (local.get 0)) (then (i32.const 7))
                  (else {deeper})))
              (func $large (param i32) (result i32)
                (if (global.get $never) (then {larger}))
                (if (result i32) (local.get 0) (then (call $r (local.get 0))) (else (i32.const 7))))
              {others})
            """));
        string? wrong = null;

        (WasmStore, WasmFunction) Load()
        {
            var store = new WasmStore { ExecutionMode = mode };
            WasmInstance? instance = null;
            var imports = new WasmImports().Add("h", "again", store.CreateFunction(
                (int n) => instance!.GetFunction("r").Invoke(n)[0].AsInt32()));
            instance = store.Instantiate(module, imports);
            return (store, instance.GetFunction("r"));
        }

        // The host's own frames, so that calls come in from every depth.
        [MethodImpl(MethodImplOptions.NoInlining)]
        static void Below(int frames, Action action)
        {
            Span<byte> used = stackalloc byte[1024];
            used[frames % used.Length] = 1;
            if (frames == 0 || !RuntimeHelpers.TryEnsureSufficientExecutionStack())
            {
                action();
            }
            else
            {
                Below(frames - 1, action);
            }

            GC.KeepAlive(used[0]);
        }

        void Call(WasmFunction function, int size, int frames)
        {
            var thread = new Thread(() => Below(frames, () =>
            {
                foreach (int depth in (ReadOnlySpan<int>)[40, 700, 20_000])
                {
                    try
                    {
                        int result = function.Invoke(depth)[0].AsInt32();
                        wrong = result == 7 ? wrong : $"{result}";
                    }
                    catch (WasmLimitException error) when (error.Kind == WasmLimitKind.CallDepth)
                    {
                    }
                }
            }), size * 1024);
            thread.Start();
            thread.Join();
        }

        (WasmStore _, WasmFunction shared) = Load();
        // Compiled ahead on a large thread, or the sweep would run while another thread is still compiling: in the
        // eager mode everything is there when this returns.
        Call(shared, 8192, 0);
        if (shape == "huge" && mode == WasmExecutionMode.Eager && RecursiveAI.OneWasm.Runtime.Compiled.Emitter.KnowsUnoptimisedFrames
            && shared.Instance!.Functions[2].Compiled is not { Unoptimised: true })
        {
            return "the huge function was not compiled as one";
        }

        var beside = Enumerable.Range(1, 3).Select(i => new Thread(() =>
        {
            (WasmStore _, WasmFunction own) = Load();
            for (int frames = 0; frames < 200; frames += 40)
            {
                Call(own, kilobytes * i, frames);
            }
        })).ToArray();
        Array.ForEach(beside, t => t.Start());
        for (int frames = 0; frames < 1200; frames += 23)
        {
            Call(shared, frames % 2 == 0 ? kilobytes : kilobytes * 4, frames);
        }

        Array.ForEach(beside, t => t.Join());

        return wrong ?? "7 swept";
    }

    // A small recursion down to near the end of the stack; there a function with a large figure and a small frame,
    // which once let what came after it go without a look for a long way; then recursion through large frames.
    // From each of many depths, so that some end right where a look still finds room.
    private static string Window(int count, WasmExecutionMode mode, int kilobytes)
    {
        string Times(string text, int n) => string.Concat(Enumerable.Repeat(text + " ", n));
        WasmModule module = WasmModule.Compile(WasmText.ToBinary($"""
            (module (global $never (mut i32) (i32.const 0))
              (func $thin (export "thin") (param i32)
                (if (global.get $never) (then {Times("(if (global.get $never) (then unreachable))", 426)}))
                (if (local.get 0) (then (call $thin (i32.sub (local.get 0) (i32.const 1))))))
              (func $large (export "large") (param i32)
                (if (global.get $never) (then {Body("window", count)}))
                (if (local.get 0) (then (call $large (i32.sub (local.get 0) (i32.const 1))))))
              (func $base (export "base") (param i32)
                (if (local.get 0) (then (call $base (i32.sub (local.get 0) (i32.const 1))))
                  (else (call $thin (i32.const 1)) (call $large (i32.const 40))))))
            """));
        int limits = 0;
        for (int depth = 0; depth < 3600; depth += 5)
        {
            var thread = new Thread(() =>
            {
                var store = new WasmStore { ExecutionMode = mode };
                WasmInstance instance = store.Instantiate(module);
                try
                {
                    instance.GetFunction("thin").Invoke(0);
                    instance.GetFunction("large").Invoke(1);
                    instance.GetFunction("base").Invoke(0);
                    instance.GetFunction("base").Invoke(depth);
                }
                catch (WasmLimitException)
                {
                    limits++;
                }
            }, kilobytes * 1024);
            thread.Start();
            thread.Join();
        }

        return limits < 720 ? "7 swept" : "limit CallDepth";
    }

    /// <summary>Runs a case in a process of its own; null when that process died, with what it wrote.</summary>
    public static (string? Outcome, string Errors) RunApart(string specification) => Apart((Variable, specification));

    /// <summary>Runs this assembly as a worker, told what to do by the environment (see StartupHook).</summary>
    public static (string? Output, string Errors) Apart(params (string Name, string Value)[] environment)
    {
        string assembly = typeof(StackCases).Assembly.Location;
        var start = new ProcessStartInfo(Environment.ProcessPath!)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        if (Path.GetFileNameWithoutExtension(start.FileName) == "dotnet")
        {
            start.ArgumentList.Add(assembly);
        }

        start.Environment["DOTNET_STARTUP_HOOKS"] = assembly;
        foreach ((string name, string value) in environment)
        {
            start.Environment[name] = value;
        }

        using Process process = Process.Start(start)!;
        Task<string> errors = process.StandardError.ReadToEndAsync();
        Task<string> output = process.StandardOutput.ReadToEndAsync();
        if (!process.WaitForExit(TimeSpan.FromSeconds(120)))
        {
            process.Kill(entireProcessTree: true);
            return (null, "timed out");
        }

        process.WaitForExit();
        string error = errors.Result;
        return (process.ExitCode == 0 ? output.Result.Trim() : null, error[..Math.Min(error.Length, 2000)]);
    }
}

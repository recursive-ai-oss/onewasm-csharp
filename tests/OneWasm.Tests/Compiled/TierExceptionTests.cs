using RecursiveAI.OneWasm.Tests.Runtime;

namespace RecursiveAI.OneWasm.Tests.Compiled;

/// <summary>Throwing and catching does the same, at the same cost in work, however each function runs.</summary>
public class TierExceptionTests
{
    private const string Thrower = """
        (module
          (tag $e (export "e") (param i32))
          (tag $f (export "f") (param i32 i64 f64 externref))
          (func $throw (export "throw") (param i32) (result i32) (throw $e (local.get 0)))
          (func (export "throwF") (param i32)
            (throw $f (local.get 0) (i64.const -5) (f64.const 2.5) (ref.null extern))))
        """;

    // It has no tag, so an exception of the other module's passes its compiled frames.
    private const string Middle = """
        (module
          (import "a" "throw" (func $throw (param i32) (result i32)))
          (func $inner (param i32) (result i32) (call $throw (local.get 0)))
          (func (export "pass") (param i32) (result i32) (call $inner (local.get 0))))
        """;

    private const string Catcher = """
        (module
          (import "a" "e" (tag $e (param i32)))
          (import "a" "f" (tag $f (param i32 i64 f64 externref)))
          (import "a" "throw" (func $foreign (param i32) (result i32)))
          (import "a" "throwF" (func $foreignF (param i32)))
          (import "b" "pass" (func $through (param i32) (result i32)))
          (import "h" "host" (func $host (param i32)))
          (tag $own (param i32 i32))
          (tag $none)
          (tag $other (param i32))
          (type $t (func (param i32) (result i32)))
          (table 4 funcref)
          (elem (i32.const 0) $throws $deeper $foreign $through)
          (func $throws (param i32) (result i32)
            (if (i32.eqz (i32.rem_u (local.get 0) (i32.const 3))) (then (return (i32.const 100))))
            (throw $e (local.get 0)))
          (func $deeper (param i32) (result i32) (i32.add (i32.const 1) (call $throws (local.get 0))))
          (func $pair (param i32) (result i32 i32) (throw $own (local.get 0) (i32.const 7)))
          (func $deep (param i32) (result i32)
            (if (result i32) (local.get 0)
              (then (call $deep (i32.sub (local.get 0) (i32.const 1))))
              (else (call $deeper (i32.const 7)))))

          (func (export "direct") (param i32) (result i32)
            (i32.add (i32.const 1000)
              (block $h (result i32)
                (try_table (result i32) (catch $e $h) (call $deeper (local.get 0))))))
          (func (export "here") (param i32) (result i32)
            (block $h (result i32)
              (try_table (result i32) (catch $other $h) (catch $e $h) (throw $e (local.get 0)))))
          (func (export "deep") (param i32) (result i32)
            (block $h (result i32)
              (try_table (catch $e $h) (drop (call $deep (local.get 0))))
              (i32.const -1)))
          (func (export "indirect") (param $x i32) (result i32) (local $i i32) (local $s i32)
            (loop $next
              (local.set $s (i32.add (local.get $s)
                (block $h (result i32)
                  (try_table (result i32) (catch $e $h)
                    (call_indirect (type $t) (local.get $x) (local.get $i))))))
              (br_if $next (i32.lt_u (local.tee $i (i32.add (local.get $i) (i32.const 1))) (i32.const 4))))
            (local.get $s))
          (func (export "pair") (param i32) (result i32)
            (block $h (result i32 i32)
              (try_table (result i32 i32) (catch $own $h) (call $pair (local.get 0))))
            i32.sub)
          (func (export "many") (param i32) (result i32) (local $l i64) (local $d f64) (local $r externref)
            (block $h (result i32 i64 f64 externref)
              (try_table (catch $f $h) (call $foreignF (local.get 0)))
              unreachable)
            local.set $r local.set $d local.set $l
            (i32.add (i32.wrap_i64 (local.get $l)))
            (i32.add (i32.trunc_f64_s (local.get $d)))
            (i32.add (ref.is_null (local.get $r))))
          (func (export "returns") (param i32) (result i32)
            (try_table (catch $e 0) (drop (call $throws (local.get 0))))
            (i32.const -3))
          (func (export "retry") (param $n i32) (result i32) (local $tries i32)
            (loop $again
              (try_table (catch_all $again)
                (local.set $tries (i32.add (local.get $tries) (i32.const 1)))
                (if (i32.lt_u (local.get $tries) (local.get $n)) (then (call $host (i32.const 1))))))
            (local.get $tries))
          (func (export "again") (param i32) (result i32)
            (block $outer (result i32)
              (try_table (result i32) (catch $e $outer)
                (block $h (result i32 exnref)
                  (try_table (catch_ref $e $h) (drop (call $foreign (local.get 0))))
                  unreachable)
                throw_ref)))
          (func (export "all") (param i32) (result i32)
            (block $outer (result i32)
              (try_table (catch $e $outer)
                (block $h (result exnref)
                  (try_table (catch_all_ref $h) (drop (call $through (local.get 0))))
                  unreachable)
                throw_ref)
              unreachable))

          (func (export "old") (param i32) (result i32)
            (try (result i32)
              (do (call $deeper (local.get 0)))
              (catch $none (i32.const 1))
              (catch $e (i32.const 2) i32.add)
              (catch_all (i32.const 3))))
          (func (export "rethrown") (param i32) (result i32) (local $seen i32)
            (try (result i32)
              (do
                (try (result i32)
                  (do (call $deeper (local.get 0)))
                  (catch_all
                    (try (do (call $host (i32.const 1))) (catch_all))
                    (local.set $seen (i32.const 5000))
                    rethrow 0)))
              (catch $e (local.get $seen) i32.add)))
          (func (export "inLoop") (param $x i32) (result i32) (local $i i32) (local $s i32)
            (try (result i32)
              (do
                (try (result i32)
                  (do (call $deeper (local.get $x)))
                  (catch $e
                    (local.set $s)
                    (loop $l
                      (local.set $s (i32.add (local.get $s) (i32.const 1)))
                      (br_if $l (i32.lt_u (local.tee $i (i32.add (local.get $i) (i32.const 1))) (i32.const 30))))
                    (if (i32.gt_u (local.get $s) (i32.const 0)) (then rethrow 1))
                    (i32.const 0))))
              (catch $e (local.get $s) i32.add)))
          (func (export "delegated") (param i32) (result i32)
            (try (result i32)
              (do
                (try (result i32)
                  (do
                    (try (result i32)
                      (do (call $deeper (local.get 0)))
                      (delegate 1)))
                  (catch_all (i32.const -100))))
              (catch $e)))
          (func $toCaller (param i32) (result i32)
            (try (result i32)
              (do (try (result i32) (do (call $throws (local.get 0))) (delegate 1)))
              (catch_all (i32.const -100))))
          (func (export "delegateOut") (param i32) (result i32)
            (try (result i32) (do (call $toCaller (local.get 0))) (catch $e)))
          (func (export "fromHandler") (param i32) (result i32)
            (try (result i32)
              (do
                (try (result i32)
                  (do (call $deeper (local.get 0)))
                  (catch $e (call $throws))))
              (catch $e (i32.const 9000) i32.add)))

          (func (export "uncaught") (param i32) (result i32) (call $deeper (local.get 0)))
          (func (export "uncaughtPair") (param i32) (result i32) (call $pair (local.get 0)) i32.add)
          (func (export "trap") (param i32) (result i32)
            (try (result i32)
              (do (drop (i32.div_u (i32.const 1) (i32.const 0))) (call $throws (local.get 0)))
              (catch_all (i32.const -1))))
          (func (export "unreachable") (param i32) (result i32)
            (block $h
              (try_table (catch_all $h) unreachable))
            (i32.const -1))
          (func (export "null") (param i32) (result i32)
            (block $h (try_table (catch_all $h) (throw_ref (ref.null exn))))
            (i32.const -1))
          ;; A reference that cannot be null, read where one that can is expected.
          (func (export "nonNull") (param i32) (result i32)
            (block $outer (result i32)
              (try_table (catch $e $outer)
                (block $all (result exnref)
                  (block $h (result (ref exn))
                    (try_table (catch_all_ref $h) (drop (call $deeper (local.get 0))))
                    unreachable))
                throw_ref)
              unreachable))
          (func $endless (param i32) (result i32)
            (try (result i32) (do (call $endless (local.get 0))) (catch_all (i32.const -1))))
          (func (export "endless") (param i32) (result i32) (call $endless (local.get 0))))
        """;

    private static readonly string[] Exports =
    [
        "direct", "here", "deep", "indirect", "pair", "many", "returns", "retry", "again", "all", "old", "rethrown",
        "inLoop", "delegated", "delegateOut", "fromHandler", "uncaught", "uncaughtPair", "trap", "unreachable", "null",
        "endless", "nonNull",
    ];

    private static (WasmInstance Instance, WasmStore Store) Load(string mode, long work)
    {
        var limits = new WasmLimits { MaxWork = work, MaxCallDepth = 300 };
        WasmStore store = mode switch
        {
            "interpreter" => new WasmStore(limits) { ExecutionMode = WasmExecutionMode.InterpreterOnly },
            "eager" => new WasmStore(limits) { ExecutionMode = WasmExecutionMode.Eager },
            "loops" => new WasmStore(limits)
            {
                ExecutionMode = WasmExecutionMode.Auto,
                CallThreshold = int.MaxValue,
                CompileLoopsAtOnce = true,
                CompileInBackground = false,
            },
            // Some functions compiled and some not, changing as the calls go on.
            _ => new WasmStore(limits) { ExecutionMode = WasmExecutionMode.Auto, CallThreshold = 3, CompileInBackground = false },
        };
        WasmInstance thrower = Wat.Load(Thrower, store: store);
        var first = new WasmImports().Add("a", "throw", thrower.GetFunction("throw"));
        WasmInstance middle = Wat.Load(Middle, first, store);
        var imports = new WasmImports()
            .Add("a", "e", thrower.GetTag("e"))
            .Add("a", "f", thrower.GetTag("f"))
            .Add("a", "throw", thrower.GetFunction("throw"))
            .Add("a", "throwF", thrower.GetFunction("throwF"))
            .Add("b", "pass", middle.GetFunction("pass"))
            .Add("h", "host", store.CreateFunction((int x) =>
            {
                throw new WasmThrownException(thrower.GetTag("e"), x);
            }));
        return (Wat.Load(Catcher, imports, store), store);
    }

    private static string Run(WasmInstance instance, WasmStore store, string name, int argument)
    {
        string outcome;
        try
        {
            outcome = instance.Call(name, argument).AsInt32().ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        catch (WasmThrownException thrown)
        {
            outcome = "thrown " + string.Join(",", thrown.Values.Select(v => v.ToString()));
        }
        catch (WasmTrapException trap)
        {
            outcome = "trap " + trap.Kind;
        }
        catch (WasmLimitException limit)
        {
            outcome = "limit " + limit.Kind;
        }

        return $"{name}({argument}): {outcome}, {store.RemainingWork} left";
    }

    [Theory]
    [InlineData("eager")]
    [InlineData("loops")]
    [InlineData("mixed")]
    public void ExceptionsDoTheSameAtTheSameCost(string mode)
    {
        (WasmInstance expected, WasmStore interpreter) = Load("interpreter", 10_000_000);
        (WasmInstance actual, WasmStore compiled) = Load(mode, 10_000_000);
        for (int pass = 0; pass < 3; pass++)
        {
            foreach (string name in Exports)
            {
                foreach (int argument in (ReadOnlySpan<int>)[1, 3, 40])
                {
                    Assert.Equal(Run(expected, interpreter, name, argument), Run(actual, compiled, name, argument));
                }
            }
        }

        if (mode == "eager")
        {
            Assert.All(Exports, name => Assert.NotNull(actual.GetFunction(name).Compiled));
        }
    }

    // The budget ends at every place in turn, the middle of a search among them.
    [Theory]
    [InlineData("eager")]
    [InlineData("mixed")]
    public void TheWorkBudgetEndsASearchAtTheSamePoint(string mode)
    {
        foreach (string name in (ReadOnlySpan<string>)["direct", "indirect", "rethrown", "delegated", "all"])
        {
            (WasmInstance expected, WasmStore interpreter) = Load("interpreter", long.MaxValue);
            (WasmInstance actual, WasmStore compiled) = Load(mode, long.MaxValue);
            for (int budget = 0; budget < 150; budget++)
            {
                interpreter.RemainingWork = budget;
                compiled.RemainingWork = budget;
                Assert.Equal(Run(expected, interpreter, name, 1), Run(actual, compiled, name, 1));
            }
        }
    }

    // A search through many frames is charged and checked on the way, as in the interpreter.
    [Fact]
    public void ALongSearchCostsTheSame()
    {
        const string text = """
            (module
              (tag $e) (tag $other)
              (func $down (param i32)
                (try_table (catch $other 0) (catch $other 0) (catch $other 0) (catch $other 0) (catch $other 0)
                  (if (local.get 0)
                    (then (call $down (i32.sub (local.get 0) (i32.const 1))))
                    (else (throw $e)))))
              (func (export "f") (param i32) (result i32)
                (block $h (try_table (catch $e $h) (call $down (local.get 0))))
                (i32.const 1)))
            """;
        WasmInstance expected = Wat.Load(text, store: new WasmStore { ExecutionMode = WasmExecutionMode.InterpreterOnly });
        WasmInstance actual = Wat.Load(text, store: new WasmStore { ExecutionMode = WasmExecutionMode.Eager });
        var checks = new int[2];
        WasmInstance[] both = [expected, actual];
        for (int i = 0; i < 2; i++)
        {
            int at = i;
            both[i].Store.Checkpoint = () => checks[at]++;
            both[i].Store.CheckpointInterval = 500;
            Assert.Equal(1, both[i].Call("f", 2_000).AsInt32());
        }

        Assert.Equal(expected.Store.RemainingWork, actual.Store.RemainingWork);
        Assert.InRange(checks[1], checks[0] - 2, checks[0] + 2);
    }

    // A vector takes two slots, so what follows one in an exception, or lives across a catch, is where only the
    // widths say.
    private const string Vectors = """
        (module
          (tag $e (param i32 v128 i64 v128 f32))
          (func $throw (param i32)
            (throw $e (local.get 0) (v128.const i32x4 1 2 3 4) (i64.const 70) (i32x4.splat (local.get 0)) (f32.const 2.5)))
          (func $pass (param v128 i32) (call $throw (local.get 1)))
          (func $sum (param i32 v128 i64 v128 f32) (result i32)
            (i32.add (local.get 0) (i32x4.extract_lane 3 (local.get 1)))
            (i32.add (i32.wrap_i64 (local.get 2)))
            (i32.add (i32x4.extract_lane 2 (local.get 3)))
            (i32.add (i32.trunc_f32_s (local.get 4))))
          (func (export "table") (param i32) (result i32) (local v128)
            (local.set 1 (i32x4.splat (i32.const 1000)))
            (i32x4.splat (i32.const 5000))
            (block $h (result i32 v128 i64 v128 f32)
              (try_table (catch $e $h) (call $pass (local.get 1) (local.get 0)))
              unreachable)
            (call $sum)
            (local.set 0)
            (i32x4.extract_lane 0)
            (i32.add (local.get 0))
            (i32.add (i32x4.extract_lane 1 (local.get 1))))
          (func (export "old") (param i32) (result i32)
            (try (result i32)
              (do
                (try (result i32)
                  (do (call $throw (local.get 0)) (i32.const 0))
                  (catch $e (call $sum) (drop) (rethrow 0))))
              (catch $e (call $sum))))
          (func (export "reference") (param i32) (result i32)
            (block $h (result i32 v128 i64 v128 f32)
              (try_table (catch $e $h)
                (block $r (result i32 v128 i64 v128 f32 exnref)
                  (try_table (catch_ref $e $r) (call $throw (local.get 0)))
                  unreachable)
                throw_ref)
              unreachable)
            (call $sum))
          (func (export "here") (param i32) (result i32) (local $i i32) (local $s i32)
            (loop $l
              (local.set $s (i32.add (local.get $s)
                (block $h (result i32 v128 i64 v128 f32)
                  (try_table (catch $e $h)
                    (throw $e (local.get 0) (v128.const i32x4 9 8 7 6) (i64.const 1) (v128.const i32x4 0 0 5 0) (f32.const 1)))
                  unreachable)
                (call $sum)))
              (br_if $l (i32.lt_u (local.tee $i (i32.add (local.get $i) (i32.const 1))) (i32.const 3))))
            (local.get $s)))
        """;

    [Theory]
    [InlineData("eager")]
    [InlineData("loops")]
    [InlineData("mixed")]
    public void VectorsGoThroughExceptions(string mode)
    {
        var interpreter = new WasmStore { ExecutionMode = WasmExecutionMode.InterpreterOnly };
        WasmStore compiled = mode switch
        {
            "eager" => new WasmStore { ExecutionMode = WasmExecutionMode.Eager },
            "loops" => new WasmStore
            {
                ExecutionMode = WasmExecutionMode.Auto,
                CallThreshold = int.MaxValue,
                CompileLoopsAtOnce = true,
                CompileInBackground = false,
            },
            _ => new WasmStore { ExecutionMode = WasmExecutionMode.Auto, CallThreshold = 3, CompileInBackground = false },
        };
        WasmInstance expected = Wat.Load(Vectors, store: interpreter);
        WasmInstance actual = Wat.Load(Vectors, store: compiled);
        string[] exports = ["table", "old", "reference", "here"];
        for (int i = 1; i < 6; i++)
        {
            foreach (string name in exports)
            {
                Assert.Equal(Run(expected, interpreter, name, i), Run(actual, compiled, name, i));
            }
        }

        if (mode == "eager")
        {
            Assert.All(exports, name => Assert.NotNull(actual.GetFunction(name).Compiled));
        }
    }

    // Many clauses of many values each are far more IL than their bytes: the function stays interpreted.
    [Fact]
    public void SearchesTooLargeToCompileLeaveTheFunctionInterpreted()
    {
        string types = string.Concat(Enumerable.Repeat(" i32", 200));
        string clauses = string.Concat(Enumerable.Repeat("(catch $big $h) ", 2000));
        string drops = string.Concat(Enumerable.Repeat("drop ", 199));
        string text = $"(module (tag $big (param{types})) (func $g) (func (export \"f\") (result i32) "
            + $"(block $h (result{types}) (try_table {clauses}(call $g)) unreachable) {drops}))";
        WasmInstance instance = Wat.Load(text, store: new WasmStore { ExecutionMode = WasmExecutionMode.Eager });
        Assert.Throws<WasmTrapException>(() => instance.GetFunction("f").Invoke());
        Assert.Null(instance.GetFunction("f").Compiled);
    }

    [Fact]
    public void CompiledCodeThrowsAndCatchesByTagWithoutAllocating()
    {
        const string text = """
            (module
              (tag $e (param i32))
              (func $throw (param i32) (throw $e (local.get 0)))
              (func $deeper (param i32) (call $throw (local.get 0)))
              (func (export "f") (param $n i32) (result i32) (local $s i32)
                (loop $l
                  (local.set $s (i32.add (local.get $s)
                    (block $h (result i32)
                      (try_table (catch $e $h) (call $deeper (local.get $n)))
                      (i32.const 0))))
                  (br_if $l (local.tee $n (i32.sub (local.get $n) (i32.const 1)))))
                (local.get $s)))
            """;
        WasmInstance instance = Wat.Load(text, store: new WasmStore { ExecutionMode = WasmExecutionMode.Eager });
        WasmFunction function = instance.GetFunction("f");
        WasmValue[] arguments = [10];
        WasmValue[] results = new WasmValue[1];
        function.Call(arguments, results);
        arguments[0] = 10_000;
        long before = GC.GetAllocatedBytesForCurrentThread();
        function.Call(arguments, results);
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 1_000);
        Assert.Equal(50_005_000, results[0].AsInt32());
    }

    // What a throw leaves of the depth shows when the next recursion goes right up to the limit.
    [Theory]
    [InlineData("eager")]
    [InlineData("mixed")]
    [InlineData("loops")]
    public void ThrowsThroughDirectCallsLeaveTheDepthAndTheWorkAsTheInterpreterDoes(string mode)
    {
        // Recursions that throw at the bottom: by what they return, and one with too many parameters to be called directly.
        (string Name, string Type, string Keep, string Drop, int More)[] kinds =
        [
            ("one", "(result i32)", "(i32.const 1)", "drop", 0),
            ("none", "", "", "", 0),
            ("vector", "(result v128)", "(v128.const i64x2 1 2)", "drop", 0),
            ("two", "(result i32 i64)", "(i32.const 1) (i64.const 2)", "drop drop", 0),
            ("wide", "(result i32)", "(i32.const 1)", "drop", 13),
        ];
        var text = new System.Text.StringBuilder("(module (tag $e (param i32)) "
            + "(func $climb (param i32) (if (local.get 0) (then (call $climb (i32.sub (local.get 0) (i32.const 1)))))) ");
        foreach ((string name, string type, string keep, string drop, int more) in kinds)
        {
            string parameters = string.Concat(Enumerable.Repeat(" i32", more));
            string arguments = string.Concat(Enumerable.Repeat(" (i32.const 0)", more));
            text.Append(System.Globalization.CultureInfo.InvariantCulture, $"""
                (func ${name} (param i32{parameters}) {type}
                  (if (i32.eqz (local.get 0)) (then (throw $e (i32.const 7))))
                  (call ${name} (i32.sub (local.get 0) (i32.const 1)){arguments}))
                (func (export "{name}") (param $throw i32) (param $climb i32) (result i32) (local $s i32) (local $i i32)
                  (loop $l
                    (local.set $s (i32.add (local.get $s)
                      (block $h (result i32)
                        (try_table (catch $e $h) (call ${name} (local.get $throw){arguments}) {drop})
                        (i32.const 0))))
                    (br_if $l (i32.lt_u (local.tee $i (i32.add (local.get $i) (i32.const 1))) (i32.const 5))))
                  (call $climb (local.get $climb))
                  (local.get $s))
                """);
        }

        text.Append(')');
        (WasmInstance expected, WasmStore interpreter) = LoadAlone("interpreter");
        (WasmInstance actual, WasmStore compiled) = LoadAlone(mode);
        foreach ((string name, _, _, _, _) in kinds)
        {
            foreach (int thrown in (ReadOnlySpan<int>)[0, 1, 5, 100, 297, 298, 299, 300])
            {
                foreach (int climbed in (ReadOnlySpan<int>)[0, 297, 298, 299, 300])
                {
                    Assert.Equal(Both(expected, interpreter, name, thrown, climbed), Both(actual, compiled, name, thrown, climbed));
                }
            }

            // Both ends of the limit are met.
            string within = Both(expected, interpreter, name, 5, 0);
            string beyond = Both(expected, interpreter, name, 5, 300);
            Assert.Contains(": 35,", within, StringComparison.Ordinal);
            Assert.Contains("limit CallDepth", beyond, StringComparison.Ordinal);
            Assert.Equal(within, Both(actual, compiled, name, 5, 0));
            Assert.Equal(beyond, Both(actual, compiled, name, 5, 300));
        }

        if (mode == "eager")
        {
            Assert.All(kinds, kind => Assert.NotNull(actual.GetFunction(kind.Name).Compiled));
        }

        (WasmInstance, WasmStore) LoadAlone(string how)
        {
            (_, WasmStore store) = Load(how, 10_000_000);
            return (Wat.Load(text.ToString(), store: store), store);
        }

        static string Both(WasmInstance instance, WasmStore store, string name, int thrown, int climbed)
        {
            string outcome;
            try
            {
                outcome = instance.Call(name, thrown, climbed).AsInt32().ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
            catch (WasmLimitException limit)
            {
                outcome = "limit " + limit.Kind;
            }

            return $"{name}({thrown}, {climbed}): {outcome}, {store.RemainingWork} left";
        }
    }

    // An exception that leaves thousands of compiled frames without tags arrives with that many steps to count.
    [Theory]
    [InlineData(WasmExecutionMode.Eager)]
    [InlineData(WasmExecutionMode.InterpreterOnly)]
    public void ASearchAfterManyCompiledFramesIsChargedInSteps(WasmExecutionMode mode)
    {
        const string plain = """
            (module
              (import "h" "throw" (func $host))
              (func $down (export "down") (param i32)
                (if (local.get 0) (then (call $down (i32.sub (local.get 0) (i32.const 1)))) (else (call $host)))))
            """;
        string clauses = string.Concat(Enumerable.Repeat("(catch $other $h) ", 20_000));
        string tagged = $"""
            (module
              (import "h" "e" (tag $e))
              (import "l" "down" (func $down (param i32)))
              (tag $other)
              (func (export "f") (result i32)
                (block $all
                  (try_table (catch_all $all)
                    (block $h (try_table {clauses} (call $down (i32.const 3000))))))
                (i32.const 1)))
            """;
        var store = new WasmStore { ExecutionMode = mode };
        var tag = store.CreateTag(new WasmTagType());
        var checkpoints = 0;
        WasmInstance below = Wat.Load(
            plain, new WasmImports().Add("h", "throw", store.CreateFunction(() => throw new WasmThrownException(tag))), store);
        WasmInstance above = Wat.Load(
            tagged, new WasmImports().Add("h", "e", tag).Add("l", "down", below.GetFunction("down")), store);
        store.CheckpointInterval = 1000;
        store.Checkpoint = () => checkpoints++;
        store.RemainingWork = 1_000_000;

        Assert.Equal(1, above.Call("f").AsInt32());

        // The same figures in both tiers: one unit for each step, seen by the checkpoint as they go.
        Assert.Equal((26, 973_992L), (checkpoints, store.RemainingWork));
        Assert.Equal(mode == WasmExecutionMode.Eager, below.Functions[^1].Compiled is not null);
    }

    // A throw costs by the values it moves, whether or not they end up in an exception object.
    [Theory]
    [InlineData(WasmExecutionMode.InterpreterOnly)]
    [InlineData(WasmExecutionMode.Eager)]
    public void AThrowOfManyValuesCostsByTheValues(WasmExecutionMode mode)
    {
        string parameters = string.Concat(Enumerable.Repeat("i32 ", 400));
        string values = string.Concat(Enumerable.Repeat("(i32.const 1) ", 400));
        string text = $"(module (tag $e (param {parameters})) (func $t {values} (throw $e)) "
            + "(func (export \"f\") (block $h (try_table (catch_all $h) (call $t)))))";
        var store = new WasmStore { ExecutionMode = mode, CompileInBackground = false };
        WasmInstance instance = Wat.Load(text, store: store);
        store.RemainingWork = 10_000;

        instance.Call("f");

        // 200 for the 400 values of 32 bytes; the rest is the calls, the code and the search.
        Assert.Equal(9_791, store.RemainingWork);
        Assert.Equal(mode == WasmExecutionMode.Eager, instance.Functions[0].Compiled is not null);
    }
}

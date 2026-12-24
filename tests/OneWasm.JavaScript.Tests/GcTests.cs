using RecursiveAI.OneEcma;
using RecursiveAI.OneWasm.Text;

namespace RecursiveAI.OneWasm.JavaScript.Tests;

// Collected objects, i31 values and string builtins at the border between script and WebAssembly.
public class GcTests
{
    private const string Guest = """
        (module
          (type $s (struct (field i32)))
          (type $chars (array (mut i16)))
          (import "wasm:js-string" "concat" (func $concat (param externref externref) (result (ref extern))))
          (import "wasm:js-string" "fromCharCodeArray"
            (func $from (param (ref null $chars) i32 i32) (result (ref extern))))
          (import "wasm:js-string" "intoCharCodeArray"
            (func $into (param externref (ref null $chars) i32) (result i32)))
          (import "text" "ab" (global $ab (ref extern)))
          (table $t (export "table") 2 (ref null any))
          (global (export "any") (mut anyref) (ref.null any))
          (func (export "make") (param i32) (result (ref $s)) local.get 0 struct.new $s)
          (func (export "read") (param (ref $s)) (result i32) local.get 0 struct.get $s 0)
          (func (export "eq") (param eqref) (result eqref) local.get 0)
          (func (export "any_") (param anyref) (result anyref) local.get 0)
          (func (export "out") (param externref) (result externref) local.get 0 any.convert_extern extern.convert_any)
          (func (export "isI31") (param externref) (result i32) local.get 0 any.convert_extern ref.test (ref i31))
          (func (export "i31") (param i32) (result i31ref) local.get 0 ref.i31)
          (func (export "ab") (param externref) (result externref) global.get $ab local.get 0 call $concat)
          (func (export "reverse") (param externref) (result externref)
            (local $a (ref $chars)) (local $n i32) (local $i i32) (local $c i32)
            i32.const 64 array.new_default $chars local.set $a
            local.get 0 local.get $a i32.const 0 call $into local.set $n
            (block $done (loop $next
              local.get $i local.get $n i32.const 2 i32.div_u i32.ge_u br_if $done
              local.get $a local.get $i array.get_u $chars local.set $c
              local.get $a local.get $i
              local.get $a local.get $n i32.const 1 i32.sub local.get $i i32.sub array.get_u $chars
              array.set $chars
              local.get $a local.get $n i32.const 1 i32.sub local.get $i i32.sub local.get $c array.set $chars
              local.get $i i32.const 1 i32.add local.set $i br $next))
            local.get $a i32.const 0 local.get $n call $from)
          (func (export "double") (param externref) (result externref)
            (loop $next local.get 0 local.get 0 call $concat local.set 0 br $next) local.get 0))
        """;

    private static ScriptEngine Engine(WasmLimits? limits = null)
    {
        var engine = new ScriptEngine(new ScriptEngineOptions
        {
            Configure = e => WasmJavaScript.Install(
                e.MainRealm, new WasmJavaScriptOptions { Limits = limits ?? WasmLimits.Default }),
        });

        // As script, so that a replay needs no host function for it.
        Run(engine, $"var guest = new Uint8Array([{string.Join(',', WasmText.ToBinary(Guest))}]);");
        Run(engine, """
            var options = { builtins: ['js-string'], importedStringConstants: 'text' };
            var x = new WebAssembly.Instance(new WebAssembly.Module(guest, options), {}).exports;
            var error = g => { try { g(); } catch (e) { return e.constructor.name; } return 'nothing'; };
            """);
        return engine;
    }

    private static string Run(ScriptEngine engine, string script) =>
        engine.ToDisplayString(engine.Evaluate(script, cancellationToken: TestContext.Current.CancellationToken));

    [Fact]
    public void AStructureIsOneOpaqueObject() => Assert.Equal(
        "object,7,true,true,true,,0,false,TypeError,TypeError,false,false,TypeError,TypeError,[object Object]",
        Run(Engine(), """
            const s = x.make(7);
            x.table.set(0, s);
            x.any.value = s;
            String([typeof s, x.read(s), x.eq(s) === s, x.table.get(0) === s, x.any.value === s,
              Object.getPrototypeOf(s), Reflect.ownKeys(s).length, Reflect.isExtensible(s),
              error(() => { s.a = 1; }), error(() => { delete s.a; }), Reflect.setPrototypeOf(s, null),
              Reflect.preventExtensions(s), error(() => x.read({})), error(() => `${s}`),
              Object.prototype.toString.call(s)])
            """));

    [Fact]
    public void NumbersAndHostValuesConvertAndAreCast() => Assert.Equal(
        "5,-5,1073741824,1.5,TypeError,TypeError,true,1,0,-1,TypeError,TypeError,TypeError",
        Run(Engine(), """
            const o = {};
            String([x.eq(5), x.any_(-5), x.any_(1073741824), x.any_(1.5), error(() => x.eq(1.5)),
              error(() => x.eq(1073741824)), x.out(o) === o, x.isI31(3), x.isI31('3'), x.i31(-1),
              error(() => x.read(null)), error(() => x.eq('a')),
              error(() => new WebAssembly.Table({ element: 'anyfunc', initial: 1 }, {}))])
            """));

    [Fact]
    public void StringBuiltinsAndConstants() => Assert.Equal(
        "abcd,\uD800cba,RuntimeError,RuntimeError,false,true,false,0",
        Run(Engine(), """
            String([x.ab('cd'), x.reverse('abc\uD800'), error(() => x.ab(1)), error(() => x.reverse('a'.repeat(65))),
              WebAssembly.validate(guest, { builtins: ['js-string', 'js-string'] }),
              WebAssembly.validate(guest, options),
              WebAssembly.validate(guest, { builtins: ['js-string'], importedStringConstants: 'wasm:js-string' }),
              WebAssembly.Module.imports(new WebAssembly.Module(guest, options)).length])
            """));

    [Fact]
    public void StringsAreChargedToTheStore() => Assert.Equal(
        "RangeError,abx",
        Run(Engine(WasmLimits.Default with { MaxStoreBytes = 16 << 20 }),
            "String([error(() => x.double('a')), x.ab('x')])"));

    [Fact]
    public void ARunThatPassesObjectsAndStringsReplays()
    {
        ScriptEngine engine = Engine();
        Assert.Equal("true,7,abcd", Run(engine, """
            const s = x.make(7);
            x.table.set(1, s);
            String([x.table.get(1) === s, x.read(s), x.ab('cd')])
            """));
        Assert.Null(engine.RecordLog.NotReplayableReason);
        ReplayResult replay = ScriptEngine.Replay(
            engine.RecordLog,
            new ReplayOptions { Configure = e => WasmJavaScript.Install(e.MainRealm) },
            TestContext.Current.CancellationToken);
        Assert.Null(replay.Exception);
        Assert.Equal("true,7,abcd", replay.Value.AsString);
    }

    private const string Hoard = """
        (module
          (import "wasm:js-string" "concat" (func $concat (param externref externref) (result (ref extern))))
          (import "wasm:js-string" "fromCharCodeArray"
            (func $from (param (ref null $chars) i32 i32) (result (ref extern))))
          (import "e" "keep" (func $keep (param externref)))
          (import "e" "num" (func $num (param i32) (result anyref)))
          (type $chars (array (mut i16)))
          (type $a (array (mut anyref)))
          (global $g (mut (ref null $a)) (ref.null $a))
          (func (export "strings") (param externref i32)
            (loop $l local.get 0 local.get 0 call $concat call $keep
              local.get 1 i32.const 1 i32.sub local.tee 1 br_if $l))
          (func (export "chars") (param i32) (result externref)
            local.get 0 array.new_default $chars i32.const 0 local.get 0 call $from)
          (func (export "numbers") (param $n i32) (local $i i32)
            local.get $n array.new_default $a global.set $g
            (loop $l global.get $g local.get $i local.get $i call $num array.set $a
              local.get $i i32.const 1 i32.add local.tee $i local.get $n i32.lt_u br_if $l))
          (export "concat" (func $concat)))
        """;

    private static ScriptEngine Hoarder(long store, int maxStringLength)
    {
        var engine = new ScriptEngine(new ScriptEngineOptions
        {
            Limits = new EngineLimits { MaxStringLength = maxStringLength },
            Configure = e => WasmJavaScript.Install(
                e.MainRealm,
                new WasmJavaScriptOptions { Limits = WasmLimits.Default with { MaxStoreBytes = store } }),
        });
        Run(engine, $"var guest = new Uint8Array([{string.Join(',', WasmText.ToBinary(Hoard))}]);");
        Run(engine, """
            var kept = [], wrap = s => s;
            var x = new WebAssembly.Instance(new WebAssembly.Module(guest, { builtins: ['js-string'] }),
              { e: { keep: s => { kept.push(wrap(s)); }, num: i => i + 5000 } }).exports;
            var error = g => { try { g(); } catch (e) { return e.constructor.name; } return 'nothing'; };
            """);
        return engine;
    }

    // As a string of its own, and as a part of one that script has not put together.
    [Theory]
    [InlineData("s => s")]
    [InlineData("s => '<' + s + '>'")]
    public void AStringStaysChargedWhileScriptHoldsIt(string wrap) => Assert.Equal(
        "RangeError,true",
        Run(Hoarder(16 << 20, 1 << 24), $"wrap = {wrap}; String([error(() => x.strings('a'.repeat(1 << 18), 200)), kept.length < 40])"));

    [Theory]
    [InlineData(1 << 20)]
    [InlineData(3_000_001)]
    public void StringsKeepToTheEnginesLongest(int max) => Assert.Equal(
        "RuntimeError,RuntimeError,nothing,nothing",
        Run(Hoarder(1 << 30, max), $"""
            const half = 'a'.repeat({max / 2}), rest = 'a'.repeat({max - (max / 2)});
            String([error(() => x.concat(half, rest + 'a')), error(() => x.chars({max + 1})),
              error(() => x.concat(half, rest)), error(() => x.chars({max}))])
            """));

    [Fact]
    public void NumbersThatBecomeI31AtTheBorderAreCharged() => Assert.Equal(
        "nothing,RangeError",
        Run(Hoarder(16 << 20, 1 << 20), "String([error(() => x.numbers(100000)), error(() => x.numbers(600000))])"));
}

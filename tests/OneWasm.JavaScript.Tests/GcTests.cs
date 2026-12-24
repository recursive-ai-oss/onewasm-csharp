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
}

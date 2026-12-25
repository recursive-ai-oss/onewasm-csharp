using RecursiveAI.OneEcma;
using RecursiveAI.OneWasm.Text;

namespace RecursiveAI.OneWasm.JavaScript.Tests;

public class ApiTests
{
    // The modules below, in the text format:
    //   Spin:    (func (export "spin") (loop (br 0)))
    //   Call:    (import "env" "f" (func)) (func (export "run") (call 0))
    //   Trap:    (func (export "run") unreachable)
    //   Recurse: (func (export "run") (call 0))
    //   Grow:    (memory (export "memory") 1) (func (export "grow") (drop (memory.grow (i32.const 1))))
    private const string Modules = """
        const module = (...sections) => new Uint8Array([0, 0x61, 0x73, 0x6d, 1, 0, 0, 0, ...sections.flat()]);
        const type = [1, 4, 1, 0x60, 0, 0], func = [3, 2, 1, 0];
        const run = index => [7, 7, 1, 3, 0x72, 0x75, 0x6e, 0, index];
        const Spin = module(type, func, [7, 8, 1, 4, 0x73, 0x70, 0x69, 0x6e, 0, 0], [10, 9, 1, 7, 0, 3, 0x40, 0x0c, 0, 0x0b, 0x0b]);
        const Call = module(type, [2, 9, 1, 3, 0x65, 0x6e, 0x76, 1, 0x66, 0, 0], func, run(1), [10, 6, 1, 4, 0, 0x10, 0, 0x0b]);
        const Trap = module(type, func, run(0), [10, 5, 1, 3, 0, 0, 0x0b]);
        const Recurse = module(type, func, run(0), [10, 6, 1, 4, 0, 0x10, 0, 0x0b]);
        const Grow = module(type, func, [5, 3, 1, 0, 1],
          [7, 17, 2, 6, 0x6d, 0x65, 0x6d, 0x6f, 0x72, 0x79, 2, 0, 4, 0x67, 0x72, 0x6f, 0x77, 0, 0],
          [10, 9, 1, 7, 0, 0x41, 1, 0x40, 0, 0x1a, 0x0b]);
        const instance = (bytes, imports) => new WebAssembly.Instance(new WebAssembly.Module(bytes), imports);
        const thrown = f => { try { f(); return 'nothing'; } catch (e) { return e.constructor.name; } };
        """;

    private static ScriptEngine Engine(EngineLimits? limits = null, WasmExecutionMode mode = WasmExecutionMode.Auto)
    {
        var engine = new ScriptEngine(new ScriptEngineOptions
        {
            Configure = e => WasmJavaScript.Install(e.MainRealm, new WasmJavaScriptOptions { ExecutionMode = mode }),
            Limits = limits ?? new EngineLimits(),
        });
        engine.Evaluate(Modules, cancellationToken: TestContext.Current.CancellationToken);
        return engine;
    }

    private static string Run(ScriptEngine engine, string script) => engine.ToDisplayString(engine.Evaluate(script, cancellationToken: TestContext.Current.CancellationToken));

    [Fact]
    public void NamespaceHasTheInterfacesAndNoGlobalsBesides() => Assert.Equal(
        "[object WebAssembly],[object WebAssembly.Module],function,function,function,function,function,undefined",
        Run(Engine(), """
            [Object.prototype.toString.call(WebAssembly), Object.prototype.toString.call(WebAssembly.Module.prototype),
             typeof WebAssembly.Instance, typeof WebAssembly.Memory, typeof WebAssembly.Table, typeof WebAssembly.Global,
             typeof WebAssembly.instantiate, typeof globalThis.Module].join()
            """));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ARefusalStopsEveryCompileAndNothingElse(bool deferred)
    {
        var engine = new ScriptEngine(new ScriptEngineOptions
        {
            Configure = e => WasmJavaScript.Install(
                e.MainRealm, new WasmJavaScriptOptions { DeferUntilUsed = deferred, RefuseCompile = () => "refused here" }),
        });
        engine.Evaluate(Modules, cancellationToken: TestContext.Current.CancellationToken);
        engine.Evaluate(
            """
            var log = [String(WebAssembly.validate(Trap)), thrown(() => new WebAssembly.Module(Trap))];
            for (const p of [WebAssembly.compile(Trap), WebAssembly.instantiate(Trap)]) p.catch(e => log.push(e.constructor.name));
            """,
            cancellationToken: TestContext.Current.CancellationToken);
        engine.Idle();
        Assert.Equal("true,CompileError,CompileError,CompileError", Run(engine, "log.join()"));
    }

    [Fact]
    public void ADeferredNamespaceAppearsAtFirstUseWithTheBuiltInsOfTheInstall()
    {
        var engine = new ScriptEngine(new ScriptEngineOptions
        {
            Configure = e => WasmJavaScript.Install(e.MainRealm, new WasmJavaScriptOptions { DeferUntilUsed = true }),
        });
        Assert.Equal(
            "function,true,[object WebAssembly],true,5,false,true,7",
            Run(engine, """
                const real = Error, before = Object.getOwnPropertyDescriptor(globalThis, 'WebAssembly');
                globalThis.Error = globalThis.Reflect = globalThis.Promise = globalThis.TypeError = Array.from = null;
                const ns = WebAssembly, after = Object.getOwnPropertyDescriptor(globalThis, 'WebAssembly');
                const native = new ns.CompileError('m') instanceof real;
                const tag = new ns.Tag({ parameters: ['i32'] });
                const arg = new ns.Exception(tag, [5]).getArg(tag, 0);
                WebAssembly = 7;
                [typeof before.get, after.value === ns, String(ns), native, arg, after.enumerable, after.writable,
                 (before.get.call(globalThis), WebAssembly)].join()
                """));
    }

    [Fact]
    public void ErrorsAreNativeLikeConstructors() => Assert.Equal(
        "true,true,CompileError,m,1,LinkError,true,false",
        Run(Engine(), """
            const a = WebAssembly.CompileError('m', { cause: 1 }), b = new WebAssembly.LinkError();
            class Own extends WebAssembly.RuntimeError {}
            [a instanceof WebAssembly.CompileError, a instanceof Error, a.name, a.message, a.cause, b.name,
             new Own() instanceof Own, Object.hasOwn(b, 'message')].join()
            """));

    [Fact]
    public void MembersCheckTheirReceiverAndArguments() => Assert.Equal(
        "TypeError,TypeError,TypeError,TypeError,RangeError",
        Run(Engine(), """
            [thrown(() => WebAssembly.Module(Trap)), thrown(() => new WebAssembly.Module(1)),
             thrown(() => Object.getOwnPropertyDescriptor(WebAssembly.Memory.prototype, 'buffer').get.call({})),
             thrown(() => new WebAssembly.Memory({})), thrown(() => new WebAssembly.Memory({ initial: 2, maximum: 1 }))].join()
            """));

    // A loader makes a shared memory to get something Atomics.wait can sleep on.
    [Fact]
    public void ASharedMemoryGivesScriptASharedArrayBuffer()
    {
        ScriptEngine engine = Engine();
        Assert.Equal(
            "timed-out",
            Run(engine, "var m = new WebAssembly.Memory({ shared: true, initial: 1, maximum: 1 }); "
                + "Atomics.wait(new Int32Array(m.buffer), 0, 0, 1)"));
        Assert.Equal(
            "[object SharedArrayBuffer],65536,true,true,1,RangeError,TypeError,LinkError",
            Run(engine, "[Object.prototype.toString.call(m.buffer), m.buffer.byteLength, Object.isFrozen(m.buffer), "
                + "m.buffer === m.buffer, m.grow(0), thrown(() => m.grow(1)), "
                + "thrown(() => new WebAssembly.Memory({ shared: true, initial: 1 })), "
                // A module that imports an ordinary memory.
                + "thrown(() => new WebAssembly.Instance(new WebAssembly.Module(new Uint8Array("
                + "[0,97,115,109,1,0,0,0, 2,8,1,1,101,1,109,2,0,1])), { e: { m } }))].join()"));
    }

    // Pages pick their build by these answers, so what script cannot use must not validate.
    [Theory]
    [InlineData("0,97,115,109,1,0,0,0, 5,4,1,3,1,1")] // a shared memory
    [InlineData("0,97,115,109,1,0,0,0, 1,4,1,96,0,0, 3,2,1,0, 5,3,1,0,1, 10,11,1,9,0,65,0,254,16,2,0,26,11")] // an atomic load
    [InlineData("0,97,115,109,1,0,0,0, 2,9,1,1,101,1,109,2,3,1,1")] // an imported shared memory
    [InlineData("0,97,115,109,1,0,0,0, 1,4,1,96,0,0, 3,2,1,0, 10,7,1,5,0,254,3,0,11")] // a fence, with no memory
    public void ThreadsAreNotOfferedToScript(string bytes)
    {
        ScriptEngine engine = Engine();
        Assert.True(WasmModule.Validate(bytes.Split(',').Select(b => byte.Parse(b, System.Globalization.CultureInfo.InvariantCulture)).ToArray()));
        Assert.Equal("false", Run(engine, $"String(WebAssembly.validate(new Uint8Array([{bytes}])))"));
        Assert.Equal(
            "CompileError",
            Run(engine, $"try {{ new WebAssembly.Module(new Uint8Array([{bytes}])); 'compiled' }} catch (e) {{ e.name }}"));
        Run(engine, $"var seen; WebAssembly.compile(new Uint8Array([{bytes}])).then(() => seen = 'compiled', e => seen = e.name);");
        engine.Idle();
        Assert.Equal("CompileError", Run(engine, "seen"));
    }

    [Theory]
    [InlineData("(module (type (struct)))")]
    [InlineData("(module (type (array i8)))")]
    [InlineData("(module (rec (type (func))))")]
    [InlineData("(module (func (param anyref)))")]
    [InlineData("(module (type $f (func)) (func (param (ref null $f))))")]
    [InlineData("(module (func (drop (ref.i31 (i32.const 0)))))")]
    [InlineData("(module (func (drop (ref.eq (ref.null eq) (ref.null eq)))))")]
    [InlineData("(module (func (drop (ref.as_non_null (ref.null func)))))")]
    public void CollectedObjectsAreOfferedToScript(string text)
    {
        byte[] module = WasmText.ToBinary(text);
        string bytes = string.Join(',', module);
        ScriptEngine engine = Engine();
        Assert.Equal("true", Run(engine, $"String(WebAssembly.validate(new Uint8Array([{bytes}])))"));
        Assert.Equal("object", Run(engine, $"typeof new WebAssembly.Module(new Uint8Array([{bytes}]))"));
    }

    [Fact]
    public void ScriptExceptionFromAnImportKeepsItsIdentity() => Assert.Equal(
        "true", Run(Engine(), """
            const error = { my: 'error' };
            const x = instance(Call, { env: { f() { throw error; } } }).exports;
            let seen; try { x.run(); } catch (e) { seen = e; }
            seen === error
            """));

    [Fact]
    public void TrapAndDeepRecursionThrowTheirErrors() => Assert.Equal(
        "RuntimeError,RangeError,RuntimeError",
        Run(Engine(), """
            const t = instance(Trap).exports, r = instance(Recurse).exports;
            [thrown(t.run), thrown(r.run), thrown(t.run)].join()
            """));

    [Fact]
    public void GrowingDetachesTheBuffer() => Assert.Equal(
        "true,0,131072,true,0,196608",
        Run(Engine(), """
            const x = instance(Grow).exports;
            const first = x.memory.buffer; x.grow(); const second = x.memory.buffer;
            const out = [first.detached, first.byteLength, second.byteLength];
            x.memory.grow(1);
            out.push(second.detached, second.byteLength, x.memory.buffer.byteLength);
            out.join()
            """));

    // Some growths find room after the memory and some do not; a buffer is exactly the memory either way.
    [Fact]
    public void ABufferIsTheMemorysSizeHoweverItGrew() => Assert.Equal(
        "0,30",
        Run(Engine(), """
            const x = instance(Grow).exports, m = x.memory;
            m.grow(15);
            let wrong = 0, last = 0;
            for (let i = 0; i < 30; i++) {
              i % 2 ? m.grow(1) : x.grow();
              if (i % 7 === 6 || i > 26) {
                const bytes = new Uint8Array(m.buffer);
                if (bytes.length !== (17 + i) * 65536 || (last && bytes[last] !== 9) || bytes[bytes.length - 1] !== 0) wrong++;
                bytes[last = bytes.length - 1] = 9;
              }
            }
            [wrong, m.buffer.byteLength / 65536 - 16].join()
            """));

    [Theory]
    [InlineData(WasmExecutionMode.InterpreterOnly)]
    [InlineData(WasmExecutionMode.Eager)]
    public void EndlessLoopIsStoppedByTheWatchdogAndTheRealmStaysUsable(WasmExecutionMode mode)
    {
        ScriptEngine engine = Engine(mode: mode);
        engine.Evaluate("const x = instance(Spin).exports, t = instance(Trap).exports", cancellationToken: TestContext.Current.CancellationToken);
        using var watchdog = new Timer(_ => engine.Interrupt(), null, 200, Timeout.Infinite);

        Assert.Throws<JsLimitException>(() => Run(engine, "try { x.spin(); } catch (e) { globalThis.caught = true; }"));

        Assert.Equal("undefined,RuntimeError", Run(engine, "[typeof caught, thrown(t.run)].join()"));
    }

    [Theory]
    [InlineData(WasmExecutionMode.InterpreterOnly)]
    [InlineData(WasmExecutionMode.Eager)]
    public void EndlessLoopIsStoppedByTheWallClock(WasmExecutionMode mode) =>
        WallClock.AssertStops(
            engine =>
            {
                engine.Evaluate(Modules, cancellationToken: TestContext.Current.CancellationToken);
                engine.Evaluate("const x = instance(Spin).exports", cancellationToken: TestContext.Current.CancellationToken);
            },
            "x.spin()",
            mode);

    // Sixteen billion values to check, far more than the half second allows.
    [Theory]
    [InlineData("new WebAssembly.Module(bytes)")]
    [InlineData("WebAssembly.validate(bytes)")]
    public void CompilingWhileScriptWaitsIsStoppedByTheWallClock(string compile)
    {
        string values = string.Concat(Enumerable.Repeat(" i32", 1000));
        byte[] module = WasmText.ToBinary(
            $"(module (func $make (result{values}) unreachable) (func $take (param{values})) (func {string.Concat(Enumerable.Repeat("call $make call $take ", 1_000_000))}))");
        WallClock.AssertStops(
            engine => engine.MainRealm.DefineData(
                engine.MainRealm.Global, "bytes", JsValue.FromObject(engine.MainRealm.NewArrayBuffer(module))),
            compile);
    }

    [Fact]
    public void LimitsStopWithTheirErrors()
    {
        var engine = new ScriptEngine(new ScriptEngineOptions
        {
            Configure = e => WasmJavaScript.Install(e.MainRealm, new WasmJavaScriptOptions
            {
                Limits = new WasmLimits { MaxModuleSize = 40, MaxStoreBytes = 1 << 20, MaxTableElements = 10 },
            }),
        });

        // A module of 41 bytes, then a memory, its growth and a table past the store's bounds.
        Assert.Equal("CompileError,false,RangeError,RangeError,RangeError,RangeError", Run(engine, """
            const thrown = f => { try { return String(f()); } catch (e) { return e.constructor.name; } };
            const large = new Uint8Array(41);
            large.set([0, 0x61, 0x73, 0x6d, 1]);
            const memory = new WebAssembly.Memory({ initial: 1 });
            [thrown(() => new WebAssembly.Module(large)), thrown(() => WebAssembly.validate(new Uint8Array(40))),
             thrown(() => new WebAssembly.Memory({ initial: 100 })), thrown(() => memory.grow(100)),
             thrown(() => new WebAssembly.Table({ element: 'anyfunc', initial: 11 })),
             thrown(() => new WebAssembly.Table({ element: 'anyfunc', initial: 1 }).grow(100))].join()
            """));
    }

    [Fact]
    public void ABufferIsNotChargedAgainForEveryGrowth()
    {
        // Over 400 buffers of up to 25 MiB, several GiB in all, in an engine allowed 64 MiB.
        ScriptEngine engine = Engine(new EngineLimits { MaxAllocatedBytes = 64 << 20 });

        Assert.Equal("26279936", Run(engine, """
            const memory = new WebAssembly.Memory({ initial: 1 });
            for (let i = 0; i < 400; i++) { memory.grow(1); memory.buffer; }
            memory.buffer.byteLength
            """));
        Assert.Null(engine.RecordLog.NotReplayableReason);
        ReplayResult replay = ScriptEngine.Replay(
            engine.RecordLog,
            new ReplayOptions { Configure = e => WasmJavaScript.Install(e.MainRealm) },
            TestContext.Current.CancellationToken);
        Assert.Null(replay.Exception);
        Assert.Null(replay.Limit);
        Assert.Equal(26279936, replay.Value.AsNumber);
    }

    [Fact]
    public void ABufferLargerThanTheAllocationLimitEndsTheRunAsAnArrayBufferWould()
    {
        ScriptEngine engine = Engine(new EngineLimits { MaxAllocatedBytes = 4 << 20 });
        engine.Evaluate("const memory = new WebAssembly.Memory({ initial: 128 })", cancellationToken: TestContext.Current.CancellationToken);

        JsLimitException limit = Assert.Throws<JsLimitException>(() => Run(engine, "try { memory.buffer; } catch (e) { }"));

        Assert.Equal(LimitKind.Memory, limit.Kind);
        Assert.Equal("65536", Run(engine, "new WebAssembly.Memory({ initial: 1 }).buffer.byteLength"));
    }

    [Fact]
    public async Task APatchedThenCannotPassOffSomethingElseAsTheModule()
    {
        ScriptEngine engine = Engine();

        JsValue result = await engine.EvaluateAsync("""
            (async () => {
              let patched = true;
              Object.prototype.then = function (resolve) {
                if (patched && this instanceof WebAssembly.Module) { patched = false; resolve(1); }
                else { delete Object.prototype.then; resolve(this); }
              };
              try { await WebAssembly.instantiate(Trap); return 'instantiated'; }
              catch (e) { return e.constructor.name; }
              finally { delete Object.prototype.then; }
            })()
            """, cancellationToken: TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromMinutes(1), TestContext.Current.CancellationToken);

        Assert.Equal("TypeError", engine.ToDisplayString(result));
    }

    [Fact]
    public void MembersAcceptObjectsOfAnotherRealm()
    {
        ScriptEngine engine = Engine();
        JsRealm other = engine.CreateRealm();
        WasmJavaScript.Install(other);
        JsValue memory = other.Evaluate(
            "new WebAssembly.Memory({ initial: 1 })", cancellationToken: TestContext.Current.CancellationToken);
        engine.MainRealm.DefineData(engine.MainRealm.Global, "other", memory);

        Assert.Equal("1,131072,TypeError", Run(engine, """
            const grow = WebAssembly.Memory.prototype.grow;
            const table = new WebAssembly.Table({ element: 'anyfunc', initial: 0 });
            [grow.call(other, 1), other.buffer.byteLength, thrown(() => grow.call(table, 1))].join()
            """));
    }

    [Fact]
    public async Task InstantiateFromBytesCopiesThemAndReadsImportsLater()
    {
        ScriptEngine engine = Engine();
        JsValue result = await engine.EvaluateAsync("""
            (async () => {
              const bytes = Call.slice(), order = [];
              const promise = WebAssembly.instantiate(bytes, { get env() { order.push('read'); return { f() { order.push('call'); } }; } });
              bytes.fill(0);
              order.push('returned');
              const { module, instance } = await promise;
              instance.exports.run();
              return [...order, module instanceof WebAssembly.Module, Object.isFrozen(instance.exports), instance.exports.run.name].join();
            })()
            """, cancellationToken: TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromMinutes(1), TestContext.Current.CancellationToken);

        Assert.Equal("returned,read,call,true,true,1", engine.ToDisplayString(result));
    }

    [Fact]
    public void ARunThatFirstUsesADeferredNamespaceReplays()
    {
        static void Configure(ScriptEngine e) =>
            WasmJavaScript.Install(e.MainRealm, new WasmJavaScriptOptions { DeferUntilUsed = true });
        var engine = new ScriptEngine(new ScriptEngineOptions { Configure = Configure });
        engine.Evaluate(Modules, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("131072", Run(engine, """
            const grow = instance(Grow), first = grow.exports.memory.buffer;
            grow.exports.grow();
            first.byteLength + 2 * grow.exports.memory.buffer.byteLength - 131072
            """));
        Assert.Null(engine.RecordLog.NotReplayableReason);
        ReplayResult replay = ScriptEngine.Replay(
            engine.RecordLog, new ReplayOptions { Configure = Configure }, TestContext.Current.CancellationToken);
        Assert.Null(replay.Exception);
        Assert.Null(replay.Limit);
        Assert.Equal(131072, replay.Value.AsNumber);
    }

    // Long code in direct calls and compiled loops, enough of it for the engine to look for a stop many times.
    private const string LongWork = """
        (module
          (func $mix (param i32) (result i32)
            STEPS local.get 0)
          (func (export "run") (param i32) (result i32) (local i32)
            (loop $l
              local.get 0 call $mix local.set 0
              STEPS
              (br_if $l (i32.lt_u (local.tee 1 (i32.add (local.get 1) (i32.const 1))) (i32.const 300000))))
            local.get 0))
        """;

    [Theory]
    [InlineData(WasmExecutionMode.Eager, WasmExecutionMode.InterpreterOnly)]
    [InlineData(WasmExecutionMode.InterpreterOnly, WasmExecutionMode.Eager)]
    [InlineData(WasmExecutionMode.Auto, WasmExecutionMode.InterpreterOnly)]
    public void ARunRecordedInOneModeReplaysInAnother(WasmExecutionMode recorded, WasmExecutionMode replayed)
    {
        string steps = string.Concat(Enumerable.Repeat("local.get 0 i32.const 13 i32.mul i32.const 7 i32.add local.set 0 ", 40));
        byte[] module = WasmText.ToBinary(LongWork.Replace("STEPS", steps, StringComparison.Ordinal));
        ScriptEngine engine = Engine(mode: recorded);
        string result = Run(engine, $"new WebAssembly.Instance(new WebAssembly.Module(new Uint8Array([{string.Join(',', module)}]))).exports.run(1)");

        Assert.Null(engine.RecordLog.NotReplayableReason);
        ReplayResult replay = ScriptEngine.Replay(
            engine.RecordLog,
            new ReplayOptions { Configure = e => WasmJavaScript.Install(e.MainRealm, new WasmJavaScriptOptions { ExecutionMode = replayed }) },
            TestContext.Current.CancellationToken);
        Assert.Null(replay.Exception);
        Assert.Null(replay.Limit);
        Assert.Equal(result, engine.ToDisplayString(replay.Value));
    }

    [Fact]
    public async Task ARunReplays()
    {
        static void Configure(ScriptEngine e) => WasmJavaScript.Install(e.MainRealm);
        ScriptEngine engine = Engine();
        await engine.EvaluateAsync("""
            (async () => {
              const { instance } = await WebAssembly.instantiate(Grow);
              const first = instance.exports.memory.buffer;
              instance.exports.grow();
              globalThis.total = first.byteLength + instance.exports.memory.buffer.byteLength;
            })()
            """, cancellationToken: TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromMinutes(1), TestContext.Current.CancellationToken);

        Assert.Equal("131072", Run(engine, "total"));
        Assert.Null(engine.RecordLog.NotReplayableReason);
        ReplayResult replay = ScriptEngine.Replay(
            engine.RecordLog, new ReplayOptions { Configure = Configure }, TestContext.Current.CancellationToken);
        Assert.Null(replay.Exception);
        Assert.Null(replay.Limit);
        Assert.Equal(131072, replay.Value.AsNumber);
    }
}

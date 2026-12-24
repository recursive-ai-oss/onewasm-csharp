using RecursiveAI.OneEcma;

namespace RecursiveAI.OneWasm.JavaScript.Tests;

/// <summary>Building the namespace at first use, when page script has had the realm to itself and when limits end it.</summary>
public class DeferredTests
{
    // Uses every part of the namespace and says "whole", or names what is wrong.
    private const string Whole = """
        (() => {
          const W = WebAssembly, names = ['validate', 'compile', 'instantiate', 'JSTag', 'promising', 'Module', 'Instance', 'Memory',
            'Table', 'Global', 'Tag', 'Exception', 'Suspending',
            'CompileError', 'LinkError', 'RuntimeError', 'SuspendError'];
          const own = Object.getOwnPropertyNames(W).join(), tags = [];
          if (own !== names.join()) return own;
          for (const name of names.slice(5, 13)) tags.push(W[name].prototype[Symbol.toStringTag] === 'WebAssembly.' + name);
          for (const name of names.slice(13)) {
            const C = W[name], e = C('m'), o = new C('n', { cause: 1 });
            tags.push(e instanceof C, e.name === name, e.message === 'm', C.length === 1, o.cause === 1, C.name === name,
              Object.getPrototypeOf(C.prototype).constructor.name === 'Error');
          }
          const tag = new W.Tag({ parameters: ['i64'] });
          tags.push(new W.Exception(tag, [5n]).getArg(tag, 0) === 5n, new W.Memory({ initial: 1 }).buffer.byteLength === 65536,
            new W.Table({ initial: 2, element: 'externref' }).length === 2, new W.Global({ value: 'i32' }, 7).value === 7,
            W.validate(new Uint8Array([0, 97, 115, 109, 1, 0, 0, 0])), Object.prototype.toString.call(W.JSTag) === '[object WebAssembly.Tag]',
            new W.Instance(new W.Module(new Uint8Array([0, 97, 115, 109, 1, 0, 0, 0]))).exports !== null);
          return tags.every(x => x) ? 'whole' : tags.join();
        })()
        """;

    private const string IsAccessor = "typeof Object.getOwnPropertyDescriptor(globalThis, 'WebAssembly').get";

    private static void Install(JsRealm realm) => WasmJavaScript.Install(realm, new WasmJavaScriptOptions { DeferUntilUsed = true });

    private static ScriptEngine Engine(EngineLimits? limits = null, Action<ScriptEngine>? more = null) => new(new ScriptEngineOptions
    {
        Configure = e =>
        {
            Install(e.MainRealm);
            more?.Invoke(e);
        },
        Limits = limits ?? new EngineLimits(),
    });

    private static string Run(ScriptEngine engine, string script, JsRealm? realm = null) =>
        engine.ToDisplayString((realm ?? engine.MainRealm).Evaluate(script, cancellationToken: TestContext.Current.CancellationToken));

    // Accessors on Object.prototype for every name a descriptor or a helper could be read by, iterators that fail,
    // indexed setters and replaced built-ins. Every one of them counts.
    private const string Tamper = """
        var hits = 0;
        const hit = () => { hits++; throw new Error('the page was asked'); };
        const accessor = Object.create(null);
        accessor.get = hit; accessor.set = hit; accessor.configurable = true;
        const define = Object.defineProperty, proto = Object.getPrototypeOf([][Symbol.iterator]());
        for (const key of ['get', 'set', 'value', 'writable', 'enumerable', 'configurable', 'name', 'message', 'prototype',
            'constructor', 'length', 'cause', 'then', 'CompileError', 'freeze', 'asIntN', 'list', 'trace']) {
          if (!Object.prototype.hasOwnProperty.call(Object.prototype, key)) define(Object.prototype, key, accessor);
        }
        for (const key of [0, 1, 2]) define(Array.prototype, key, accessor);
        Array.prototype[Symbol.iterator] = hit;
        proto.next = hit;
        Array.prototype.push = Array.from = Object.defineProperty = Object.create = Object.setPrototypeOf = hit;
        Object.freeze = Reflect.construct = Reflect.apply = BigInt.asIntN = Promise.resolve = Promise.prototype.then = hit;
        globalThis.Error = globalThis.TypeError = globalThis.Promise = globalThis.Reflect = globalThis.Symbol = hit;
        """;

    [Fact]
    public void BuildingAsksNothingOfThePage()
    {
        var engine = Engine();
        Run(engine, Tamper);
        Assert.Equal("object,0,function,function", Run(engine, """
            const ns = WebAssembly;
            `${typeof ns},${hits},${typeof ns.Module},${typeof ns.RuntimeError}`;
            """));
    }

    [Fact]
    public void ADescriptorGetterOfThePageIsNotTheNamespacesOwn()
    {
        var engine = Engine();
        Assert.Equal("object,7,7", Run(engine, """
            const own = Object.getOwnPropertyDescriptor(globalThis, 'WebAssembly').get;
            WebAssembly = 7;
            Object.prototype.get = own;
            const held = own.call(globalThis);
            `${typeof held},${WebAssembly},${globalThis.WebAssembly}`;
            """));
    }

    [Theory]
    [InlineData("freeze")]
    [InlineData("seal")]
    [InlineData("preventExtensions")]
    public void AGlobalThePageLockedStillHasTheNamespace(string how)
    {
        var engine = Engine();
        Run(engine, $"Object.{how}(globalThis);");
        Assert.Equal("true", Run(engine, "WebAssembly === WebAssembly"));
        Assert.Equal("whole", Run(engine, Whole));
    }

    // Reads the namespace with more and more of the budget used up, so that the build is cut at every point it can
    // be, and each time again with a budget to spare. Returns how often it was cut before script could see it.
    private static int CutAndRepeat(EngineLimits limits, Func<int, string> use, int from, int to, int step, bool memory)
    {
        int cut = 0;
        for (int used = from; used <= to; used += step)
        {
            var engine = Engine(limits);
            Run(engine, "var reached = false");
            try
            {
                engine.RunWithBudget(() => Run(engine, use(used) + "; reached = true; typeof WebAssembly"), memory);
                continue;
            }
            catch (JsLimitException)
            {
            }

            engine.RunWithBudget(
                () =>
                {
                    // Still the accessor: nothing of the namespace was published.
                    if (Run(engine, "reached && " + IsAccessor + " === 'function'") == "true")
                    {
                        cut++;
                    }

                    Assert.Equal("whole", Run(engine, Whole));
                },
                memory);
        }

        return cut;
    }

    [Fact]
    public void ABuildCutOffByTheStepLimitIsRepeatedWhole() => Assert.True(CutAndRepeat(
        new EngineLimits { Fuel = 50_000 }, used => $"for (let i = 0; i < {used}; i++) {{}}", 47_000, 50_000, 7, memory: false) > 0);

    [Fact]
    public void ABuildCutOffByTheMemoryLimitIsRepeatedWhole() => Assert.True(CutAndRepeat(
        new EngineLimits { MaxAllocatedBytes = 1 << 20 }, used => $"var kept = new ArrayBuffer({used})",
        (1 << 20) - 40_000, 1 << 20, 256, memory: true) > 10);

    private static void DefineStop(ScriptEngine engine, Action stop) => engine.MainRealm.DefineData(
        engine.MainRealm.Global, "stop", JsValue.FromObject(engine.MainRealm.NewFunction("stop", 0, (_, _) =>
        {
            stop();
            return JsValue.Undefined;
        })));

    // The engine looks for the request only every few thousand steps, so the loop moves that look about the build.
    [Fact]
    public void ABuildCutOffByAnInterruptIsRepeatedWhole()
    {
        int cut = 0;
        for (int steps = 0; steps <= 8_200; steps += 7)
        {
            var engine = Engine(more: e => DefineStop(e, e.Interrupt));
            Run(engine, "var reached = false");
            try
            {
                Run(engine, $"stop(); for (let i = 0; i < {steps}; i++) {{}} reached = true; typeof WebAssembly");
            }
            catch (JsLimitException)
            {
                cut += Run(engine, "reached && " + IsAccessor + " === 'function'") == "true" ? 1 : 0;
            }

            engine.ClearInterrupt();
            Assert.Equal("whole", Run(engine, Whole));
        }

        Assert.True(cut > 0);
    }

    [Fact]
    public void ATerminatedEngineStaysTerminated()
    {
        var engine = Engine(more: e => DefineStop(e, e.Terminate));
        Assert.Throws<JsLimitException>(() => Run(engine, "stop(); WebAssembly"));
        Assert.Throws<JsLimitException>(() => Run(engine, "WebAssembly"));
    }

    [Fact]
    public void EveryRealmOfAnEngineBuildsItsOwn()
    {
        JsRealm? second = null, third = null;
        var engine = Engine(more: e =>
        {
            second = e.CreateRealm();
            third = e.CreateRealm();
            Install(second);
            Install(third);
        });
        Run(engine, Tamper, second);
        Assert.Equal("0", Run(engine, "typeof WebAssembly.Tag, hits", second));
        Assert.Equal("whole", Run(engine, Whole));
        Assert.Equal("whole", Run(engine, Whole, third));

        JsValue Namespace(JsRealm realm) => realm.Get(realm.Global, "WebAssembly");
        engine.MainRealm.DefineData(engine.MainRealm.Global, "other", Namespace(third!));
        engine.MainRealm.DefineData(engine.MainRealm.Global, "tampered", Namespace(second!));
        Assert.Equal("false,true,true,false,true", Run(engine, """
            const bytes = new Uint8Array([0, 97, 115, 109, 1, 0, 0, 0]);
            [other.Module === WebAssembly.Module, other.JSTag === WebAssembly.JSTag,
             new other.Instance(new WebAssembly.Module(bytes)) instanceof other.Instance,
             tampered.CompileError === other.CompileError,
             new tampered.Instance(new other.Module(bytes)) instanceof tampered.Instance].join()
            """));
    }

    [Fact]
    public void ARunWithABuildCutOffAndRepeatedReplays()
    {
        static void Configure(ScriptEngine e)
        {
            Install(e.MainRealm);
            DefineStop(e, () => { });
        }

        var limits = new EngineLimits { Fuel = 50_000 };
        int cut = 0;
        for (int used = 47_000; used <= 50_000 && cut < 3; used += 7)
        {
            var engine = new ScriptEngine(new ScriptEngineOptions { Configure = Configure, Limits = limits });
            Run(engine, "var reached = false");
            try
            {
                engine.RunWithBudget(() => Run(engine, $"for (let i = 0; i < {used}; i++) {{}} reached = true; WebAssembly"));
                continue;
            }
            catch (JsLimitException)
            {
            }

            bool midway = false;
            string result = "";
            engine.RunWithBudget(() =>
            {
                midway = Run(engine, "reached && " + IsAccessor + " === 'function'") == "true";
                result = Run(engine, Whole);
            });
            Assert.Equal("whole", result);
            if (!midway)
            {
                continue;
            }

            cut++;
            Assert.Null(engine.RecordLog.NotReplayableReason);
            ReplayResult replay = ScriptEngine.Replay(
                engine.RecordLog, new ReplayOptions { Configure = Configure }, TestContext.Current.CancellationToken);
            Assert.Null(replay.Exception);
            Assert.Null(replay.Limit);
            Assert.Equal("whole", replay.Value.AsString);
        }

        Assert.True(cut > 0);
    }
}

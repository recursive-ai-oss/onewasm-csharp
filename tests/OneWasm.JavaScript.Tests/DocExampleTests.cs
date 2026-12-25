using System.Text;
using System.Text.RegularExpressions;
using RecursiveAI.OneEcma;
using RecursiveAI.OneWasm.Text;

#pragma warning disable xUnit1051 // The examples are what a reader copies: no test cancellation token in them.

namespace RecursiveAI.OneWasm.JavaScript.Tests;

/// <summary>
/// The C# examples of the README, the package readmes and the guide. Each is copied here, where it is compiled and
/// run, and the last test fails when a document and its copy differ.
/// </summary>
public partial class DocExampleTests
{
    private static readonly string[] Documents = ["README.md", "PACKAGE.OneWasm.md", "PACKAGE.OneWasm.JavaScript.md", "guide.md"];

    [Fact]
    public void RunAModule()
    {
        // A module is usually a .wasm file (File.ReadAllBytes); the text format works too.
        byte[] bytes = WasmText.ToBinary("""
            (module
              (func (export "add") (param i32 i32) (result i32)
                local.get 0
                local.get 1
                i32.add))
            """);

        var store = new WasmStore();
        WasmInstance instance = store.Instantiate(WasmModule.Compile(bytes));
        int sum = instance.GetFunction("add").Invoke(2, 3)[0].AsInt32();
        Console.WriteLine(sum); // 5

        Assert.Equal(5, sum);
    }

    [Fact]
    public void HostFunction()
    {
        byte[] bytes = WasmText.ToBinary("""
            (module
              (import "env" "log" (func $log (param i32 i32)))
              (memory (export "memory") 1)
              (data (i32.const 8) "hello")
              (func (export "run")
                i32.const 8
                i32.const 5
                call $log))
            """);

        var store = new WasmStore();
        WasmFunction log = store.CreateFunction(
            new WasmFunctionType([WasmValueType.I32, WasmValueType.I32], []),
            (caller, arguments, results) =>
            {
                // The module chooses both numbers: out of range, GetString throws, and the exception reaches your caller.
                byte[] memory = caller.Instance!.GetMemory("memory").Buffer;
                Console.WriteLine(Encoding.UTF8.GetString(memory, arguments[0].AsInt32(), arguments[1].AsInt32())); // hello
            });

        WasmImports imports = new WasmImports().Add("env", "log", log);
        store.Instantiate(WasmModule.Compile(bytes), imports).GetFunction("run").Invoke();
    }

    [Fact]
    public void DelegateAsHostFunction()
    {
        var store = new WasmStore();
        WasmFunction multiply = store.CreateFunction((int a, int b) => a * b);
        Console.WriteLine(multiply.Invoke(6, 7)[0].AsInt32()); // 42

        Assert.Equal(42, multiply.Invoke(6, 7)[0].AsInt32());
    }

    [Fact]
    public void Limits()
    {
        byte[] bytes = WasmText.ToBinary("""(module (func (export "spin") (loop br 0)))""");

        WasmLimits limits = WasmLimits.Default with
        {
            MaxStoreBytes = 64 << 20,                     // memories, tables, stacks, objects and code
            MaxCallDepth = 2_000,
            MaxWork = 1_000_000,                          // calls, loop turns and long stretches of code
            MaxExecutionTime = TimeSpan.FromSeconds(10),  // for each call from the host
        };

        var store = new WasmStore(limits);
        WasmInstance instance = store.Instantiate(WasmModule.Compile(bytes, limits));
        try
        {
            instance.GetFunction("spin").Invoke();
        }
        catch (WasmLimitException e)
        {
            Console.WriteLine(e.Kind); // Work
        }

        Assert.Equal(0, store.RemainingWork);
    }

    [Fact]
    public void JavaScript()
    {
        var engine = new ScriptEngine(new ScriptEngineOptions
        {
            Configure = e => WasmJavaScript.Install(e.MainRealm),
        });

        // The bytes are a module that exports add(i32, i32).
        JsValue result = engine.Evaluate("""
            const bytes = new Uint8Array([
              0,97,115,109, 1,0,0,0, 1,7,1,96,2,127,127,1,127, 3,2,1,0,
              7,7,1,3,97,100,100,0,0, 10,9,1,7,0,32,0,32,1,106,11]);
            const { exports } = new WebAssembly.Instance(new WebAssembly.Module(bytes));
            exports.add(2, 3);
            """);
        Console.WriteLine(engine.ToDisplayString(result)); // 5

        Assert.Equal("5", engine.ToDisplayString(result));
    }

    [Fact]
    public void JavaScriptWithPromises()
    {
        var options = new WasmJavaScriptOptions { Limits = WasmLimits.Default with { MaxStoreBytes = 64 << 20 } };
        var engine = new ScriptEngine(new ScriptEngineOptions
        {
            Configure = e => WasmJavaScript.Install(e.MainRealm, options),
        });

        // The bytes are a module that exports add(i32, i32). Compiling from bytes runs on the thread pool.
        engine.Evaluate("""
            const bytes = new Uint8Array([
              0,97,115,109, 1,0,0,0, 1,7,1,96,2,127,127,1,127, 3,2,1,0,
              7,7,1,3,97,100,100,0,0, 10,9,1,7,0,32,0,32,1,106,11]);
            var sum;
            WebAssembly.instantiate(bytes).then(({ instance }) => { sum = instance.exports.add(2, 3); });
            """);
        engine.RunUntilIdle(); // runs the compile's completion and the promise reactions
        Console.WriteLine(engine.ToDisplayString(engine.Evaluate("sum"))); // 5

        Assert.Equal("5", engine.ToDisplayString(engine.Evaluate("sum")));
    }

    [Fact]
    public void JavaScriptExceptions()
    {
        var engine = new ScriptEngine(new ScriptEngineOptions
        {
            Configure = e => WasmJavaScript.Install(e.MainRealm),
        });

        // The module imports the tag env.tag (param i32) and exports fail(), which throws it with 42.
        JsValue result = engine.Evaluate("""
            const bytes = new Uint8Array([
              0,97,115,109, 1,0,0,0, 1,8,2,96,1,127,0,96,0,0, 2,12,1,3,101,110,118,3,116,97,103,4,0,0,
              3,2,1,1, 7,8,1,4,102,97,105,108,0,0, 10,8,1,6,0,65,42,8,0,11]);
            const tag = new WebAssembly.Tag({ parameters: ['i32'] });
            const { exports } = new WebAssembly.Instance(new WebAssembly.Module(bytes), { env: { tag } });
            let caught;
            try { exports.fail(); } catch (e) { caught = e.is(tag) && e.getArg(tag, 0); }
            caught;
            """);
        Console.WriteLine(engine.ToDisplayString(result)); // 42

        Assert.Equal("42", engine.ToDisplayString(result));
    }

    private sealed class BytesBody(byte[] bytes) : IWasmStreamingBody
    {
        public void Read(WasmStreamingSink sink)
        {
            sink.Write(bytes); // once for every piece that arrives
            sink.Complete();   // or sink.Fail(reason)
        }

        public void Cancel()
        {
            // Stop reading: no more bytes are wanted.
        }
    }

    [Fact]
    public void Streaming()
    {
        byte[] add = WasmText.ToBinary("""
            (module (func (export "add") (param i32 i32) (result i32) local.get 0 local.get 1 i32.add))
            """);
        var options = new WasmJavaScriptOptions
        {
            StreamingSource = (realm, response) => response.IsString && response.AsString == "add.wasm"
                ? new BytesBody(add)
                : throw realm.NewException("TypeError", "not a response"),
        };
        var engine = new ScriptEngine(new ScriptEngineOptions
        {
            Configure = e => WasmJavaScript.Install(e.MainRealm, options),
        });

        engine.Evaluate("""
            var sum;
            WebAssembly.instantiateStreaming('add.wasm').then(({ instance }) => { sum = instance.exports.add(2, 3); });
            """);
        engine.RunUntilIdle();
        Console.WriteLine(engine.ToDisplayString(engine.Evaluate("sum"))); // 5

        Assert.Equal("5", engine.ToDisplayString(engine.Evaluate("sum")));
    }

    [Fact]
    public void RefusingToCompile()
    {
        var options = new WasmJavaScriptOptions { RefuseCompile = () => "this page may not compile WebAssembly" };
        var engine = new ScriptEngine(new ScriptEngineOptions
        {
            Configure = e => WasmJavaScript.Install(e.MainRealm, options),
        });

        // The bytes are an empty module.
        JsValue result = engine.Evaluate("""
            let outcome = 'compiled';
            try { new WebAssembly.Module(new Uint8Array([0,97,115,109, 1,0,0,0])); }
            catch (e) { outcome = `${e.name}: ${e.message}`; }
            outcome;
            """);
        Console.WriteLine(engine.ToDisplayString(result)); // CompileError: WebAssembly.Module: this page may not compile WebAssembly

        Assert.Equal("CompileError: WebAssembly.Module: this page may not compile WebAssembly", engine.ToDisplayString(result));
    }

    [Fact]
    public void DeferredNamespace()
    {
        var options = new WasmJavaScriptOptions { DeferUntilUsed = true };
        var engine = new ScriptEngine(new ScriptEngineOptions
        {
            Configure = e => WasmJavaScript.Install(e.MainRealm, options),
        });

        JsValue result = engine.Evaluate("""
            const property = () => Object.getOwnPropertyDescriptor(globalThis, 'WebAssembly');
            const before = typeof property().get;   // an accessor stands in for the namespace
            WebAssembly;                            // the first read builds it
            `${before}, then ${typeof property().value}`;
            """);
        Console.WriteLine(engine.ToDisplayString(result)); // function, then object

        Assert.Equal("function, then object", engine.ToDisplayString(result));
    }

    [Fact]
    public void DeferredAndRefusing()
    {
        var options = new WasmJavaScriptOptions
        {
            DeferUntilUsed = true,                        // build WebAssembly when script first reads it
            RefuseCompile = () => "compiling is off",     // or null to allow
        };
        var engine = new ScriptEngine(new ScriptEngineOptions
        {
            Configure = e => WasmJavaScript.Install(e.MainRealm, options),
        });

        JsValue result = engine.Evaluate("""
            let outcome = 'compiled';
            try { new WebAssembly.Module(new Uint8Array([0,97,115,109, 1,0,0,0])); }
            catch (e) { outcome = e.message; }
            outcome;
            """);
        Console.WriteLine(engine.ToDisplayString(result)); // WebAssembly.Module: compiling is off

        Assert.Equal("WebAssembly.Module: compiling is off", engine.ToDisplayString(result));
    }

    [Fact]
    public void EveryExampleInTheDocumentsIsOneOfThese()
    {
        string source = Unindented(Read("DocExampleTests.cs"));
        foreach (string document in Documents)
        {
            MatchCollection blocks = CSharpBlock().Matches(Read(document).ReplaceLineEndings("\n"));
            Assert.NotEmpty(blocks);
            foreach (Match block in blocks)
            {
                string code = block.Groups[1].Value;
                foreach (Match directive in UsingDirective().Matches(code))
                {
                    // Namespaces that are in scope here without a directive still have to exist.
                    Assert.Contains(directive.Groups[1].Value, (string[])["System.Text", "RecursiveAI.OneEcma", "RecursiveAI.OneWasm", "RecursiveAI.OneWasm.Text", "RecursiveAI.OneWasm.JavaScript"]);
                }

                Assert.Contains(Unindented(UsingDirective().Replace(code, "")), source, StringComparison.Ordinal);
            }
        }
    }

    private static string Read(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "docs-under-test", name));

    // Compared line by line without indentation and blank lines.
    private static string Unindented(string code) =>
        string.Join('\n', code.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));

    [GeneratedRegex("^```csharp\n(.*?)^```$", RegexOptions.Multiline | RegexOptions.Singleline)]
    private static partial Regex CSharpBlock();

    [GeneratedRegex("^using ([A-Za-z.]+);\n", RegexOptions.Multiline)]
    private static partial Regex UsingDirective();
}

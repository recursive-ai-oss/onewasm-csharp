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
            MaxStoreBytes = 64 << 20,                     // memories, tables, stacks and code
            MaxCallDepth = 2_000,
            MaxWork = 1_000_000,                          // counted at calls and loop turns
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

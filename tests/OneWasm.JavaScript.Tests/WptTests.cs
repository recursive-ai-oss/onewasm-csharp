using System.Text;
using System.Text.RegularExpressions;
using RecursiveAI.OneEcma;

namespace RecursiveAI.OneWasm.JavaScript.Tests;

/// <summary>
/// The web-platform-tests of the JavaScript API (<c>wasm/jsapi</c>), run on a bare <see cref="ScriptEngine"/>.
/// <c>fetch-wpt.sh</c> fetches them; set <c>ONEWASM_WPT</c> to the folder it prints. The results of every file are
/// compared with <c>wpt-results.txt</c>; set <c>ONEWASM_WPT_RECORD</c> to a path to write them there instead.
/// </summary>
public sealed partial class WptTests
{
    [GeneratedRegex(@"^// META: script=(\S+)", RegexOptions.Multiline)]
    private static partial Regex Scripts();

    [Fact]
    public void ResultsAreAsRecorded()
    {
        string? root = Environment.GetEnvironmentVariable("ONEWASM_WPT");
        Assert.SkipWhen(string.IsNullOrEmpty(root), "ONEWASM_WPT is not set.");

        var report = new StringBuilder();
        foreach (string file in Directory
            .EnumerateFiles(Path.Combine(root!, "wasm", "jsapi"), "*.any.js", SearchOption.AllDirectories)
            .Order(StringComparer.Ordinal))
        {
            report.Append(Path.GetRelativePath(root!, file).Replace('\\', '/')).Append(": ").Append(Run(root!, file)).Append('\n');
        }

        if (Environment.GetEnvironmentVariable("ONEWASM_WPT_RECORD") is { Length: > 0 } record)
        {
            File.WriteAllText(record, report.ToString());
            return;
        }

        string expected = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "wpt-results.txt"));
        Assert.Equal(expected.ReplaceLineEndings("\n"), report.ToString());
    }

    // "passed/total", then the harness error and the names of the subtests that did not pass.
    private static string Run(string root, string file)
    {
        var engine = new ScriptEngine(new ScriptEngineOptions
        {
            Configure = e => WasmJavaScript.Install(e.MainRealm, new WasmJavaScriptOptions { PromiseIntegration = true }),
            ThrowOnUnhandledRejection = false,
        });
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        void Load(string path) => engine.Evaluate(File.ReadAllText(path), Path.GetFileName(path), deadline.Token);
        try
        {
            engine.Evaluate("var self = globalThis;");

            // idlharness.any.js reads the IDL and a module with fetch().
            string Served(ReadOnlySpan<JsValue> args) => Path.Combine(root, args[0].AsString.TrimStart('/'));
            engine.DefineGlobalFunction("readText", 1, (_, args) => JsValue.FromString(File.ReadAllText(Served(args))));
            engine.DefineGlobalFunction("readBytes", 1, (_, args) =>
                JsValue.FromObject(engine.MainRealm.NewArrayBuffer(File.ReadAllBytes(Served(args)))));
            engine.Evaluate("""
                self.fetch = async path => ({
                  ok: true, text: async () => readText(path), arrayBuffer: async () => readBytes(path),
                });
                """);
            Load(Path.Combine(root, "resources", "testharness.js"));
            engine.Evaluate("""
                setup({ explicit_done: true, explicit_timeout: true });
                var results = '';
                add_completion_callback((tests, status) => {
                  const clean = s => String(s).replace(/[\s\x00-\x1f]+/g, ' ').trim();
                  const failed = tests.filter(t => t.status !== 0);
                  results = `${tests.length - failed.length}/${tests.length}`
                    + (status.status === 0 ? '' : ` harness: ${clean(status.message)}`)
                    + failed.map(t => `\n  ${clean(t.name)} | ${clean(t.message).slice(0, 160)}`).join('');
                });
                """);
            string source = File.ReadAllText(file);
            foreach (Match script in Scripts().Matches(source))
            {
                string name = script.Groups[1].Value;

                // The test server serves the IDL parser under this name.
                name = name == "/resources/WebIDLParser.js" ? "/resources/webidl2/lib/webidl2.js" : name;
                Load(name.StartsWith('/')
                    ? Path.Combine(root, name.TrimStart('/'))
                    : Path.Combine(Path.GetDirectoryName(file)!, name));
            }

            Load(file);
            engine.Evaluate("done()");
            engine.RunUntilIdle(deadline.Token);
            string results = engine.ToDisplayString(engine.Evaluate("results"));
            return results.Length > 0 ? results : "did not complete";
        }
        catch (Exception error)
        {
            return "did not run: " + error.Message.Split('\n')[0];
        }
    }
}

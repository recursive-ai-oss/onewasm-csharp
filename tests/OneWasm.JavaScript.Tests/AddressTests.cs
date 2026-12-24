using RecursiveAI.OneEcma;
using RecursiveAI.OneWasm.Text;

namespace RecursiveAI.OneWasm.JavaScript.Tests;

// Memories and tables with 64-bit addresses, whose numbers are BigInts in script, and several memories.
public class AddressTests
{
    private static string Run(string script)
    {
        var engine = new ScriptEngine(new ScriptEngineOptions { Configure = e => WasmJavaScript.Install(e.MainRealm) });
        byte[] guest = WasmText.ToBinary("""
            (module
              (import "e" "m" (memory i64 1))
              (memory (export "other") 2)
              (table (export "table") i64 1 funcref)
              (export "memory" (memory 0)))
            """);
        string source = $"var guest = new Uint8Array([{string.Join(',', guest)}]);"
            + "var thrown = f => { try { f(); return 'nothing'; } catch (e) { return e.constructor.name; } };";
        engine.Evaluate(source, cancellationToken: TestContext.Current.CancellationToken);
        return engine.ToDisplayString(engine.Evaluate(script, cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public void AMemoryWith64BitAddressesTakesAndGivesBigInts() => Assert.Equal(
        "1n,131072,TypeError,TypeError,TypeError,RangeError,RangeError,nothing",
        Run("""
            const m = new WebAssembly.Memory({ address: 'i64', initial: 1n, maximum: 0x100000000n });
            [typeof m.grow(1n) === 'bigint' ? '1n' : 'number', m.buffer.byteLength, thrown(() => m.grow(1)),
             thrown(() => m.grow(-1n)), thrown(() => m.grow(2n ** 64n)), thrown(() => m.grow(2n ** 64n - 1n)),
             thrown(() => new WebAssembly.Memory({ address: 'i64', initial: 0x100000000n })),
             thrown(() => new WebAssembly.Instance(new WebAssembly.Module(guest), { e: { m } }))].join()
            """));

    [Fact]
    public void ATableWith64BitIndexesTakesAndGivesBigInts() => Assert.Equal(
        "bigint,1,bigint,3,null,RangeError,TypeError,TypeError,TypeError",
        Run("""
            const t = new WebAssembly.Table({ address: 'i64', element: 'anyfunc', initial: 1n });
            const before = t.grow(2n);
            t.set(2n, null);
            [typeof before, before, typeof t.length, t.length, String(t.get(2n)), thrown(() => t.get(3n)),
             thrown(() => t.get(1)), thrown(() => t.grow(1)),
             thrown(() => new WebAssembly.Table({ address: 'i128', element: 'anyfunc', initial: 1 }))].join()
            """));

    [Fact]
    public void AModuleExportsEachOfItsMemories() => Assert.Equal(
        "65536,131072,1,bigint,TypeError",
        Run("""
            const m = new WebAssembly.Memory({ address: 'i64', initial: 1n });
            const x = new WebAssembly.Instance(new WebAssembly.Module(guest), { e: { m } }).exports;
            const narrow = new WebAssembly.Memory({ initial: 1 });
            [x.memory.buffer.byteLength, x.other.buffer.byteLength, x.table.length.toString(), typeof x.table.length,
             thrown(() => narrow.grow(1n))].join()
            """));

    // Numbers far past 64 bits, given as they are or by valueOf, are refused and not cut down to a small one.
    [Fact]
    public void AHugeBigIntIsRefused() => Assert.Equal(
        "0",
        Run("""
            const big = 2n ** 1048576n;
            const m = new WebAssembly.Memory({ address: 'i64', initial: 1n });
            const t = new WebAssembly.Table({ address: 'i64', element: 'anyfunc', initial: 1n });
            const values = [big + 1n, -big + 1n, { valueOf: () => big + 1n }];
            const calls = [
              v => new WebAssembly.Memory({ address: 'i64', initial: v }),
              v => new WebAssembly.Memory({ address: 'i64', initial: 0n, maximum: v }),
              v => new WebAssembly.Table({ address: 'i64', element: 'anyfunc', initial: v }),
              v => m.grow(v), v => t.grow(v), v => t.get(v), v => t.set(v, null),
            ];
            String(values.flatMap(v => calls.map(c => thrown(() => c(v)))).filter(r => r !== 'TypeError').length)
            """));
}

using RecursiveAI.OneWasm.Text;

namespace RecursiveAI.OneWasm.AotSmoke;

internal static class CoreSmoke
{
    private const string Text = """
        (module
          (import "env" "twice" (func $twice (param i32) (result i32)))
          (import "env" "again" (func $again))
          (memory (export "memory") 1 4)
          (type $unary (func (param i32) (result i32)))
          (table 2 funcref)
          (elem (i32.const 0) $square $twice)
          (func $square (type $unary) (i32.mul (local.get 0) (local.get 0)))
          (func (export "indirect") (param i32 i32) (result i32)
            (call_indirect (type $unary) (local.get 1) (local.get 0)))
          (func (export "grow") (result i32)
            (drop (memory.grow (i32.const 1)))
            (i32.store (i32.const 65536) (i32.const 42))
            (memory.size))
          (func (export "divide") (param i32 i32) (result i32) (i32.div_s (local.get 0) (local.get 1)))
          (func (export "spin") (loop (br 0)))
          (func $recurse (export "recurse") (call $recurse))
          (func (export "reenter") (call $again)))
        """;

    public static void Run()
    {
        WasmModule module = WasmModule.Compile(WasmText.ToBinary(Text));
        var store = new WasmStore(new WasmLimits { MaxWork = 1_000_000 });
        WasmInstance? instance = null;
        var imports = new WasmImports()
            .Add("env", "twice", store.CreateFunction<int, int>(x => 2 * x))
            .Add("env", "again", store.CreateFunction(() => { instance!.GetFunction("reenter").Invoke(); }));
        instance = store.Instantiate(module, imports);

        WasmFunction indirect = instance.GetFunction("indirect");
        Check.Equal(49, indirect.Invoke(0, 7)[0].AsInt32(), "call_indirect to WebAssembly");
        Check.Equal(14, indirect.Invoke(1, 7)[0].AsInt32(), "call_indirect to the host");
        Check.Equal(
            WasmTrapKind.UndefinedElement,
            Check.Throws<WasmTrapException>(() => indirect.Invoke(2, 7), "call_indirect past the table").Kind,
            "trap kind");

        Check.Equal(2, instance.GetFunction("grow").Invoke()[0].AsInt32(), "memory.grow");
        WasmMemory memory = instance.GetMemory("memory");
        Check.Equal(2L, memory.PageCount, "page count");
        Check.Equal((byte)42, memory.Buffer[65536], "grown memory");

        Check.Equal(
            WasmTrapKind.IntegerDivideByZero,
            Check.Throws<WasmTrapException>(() => instance.GetFunction("divide").Invoke(1, 0), "divide").Kind,
            "trap kind");

        // The host stack and the call depth are bounded however the calls nest.
        Check.Equal(
            WasmLimitKind.CallDepth,
            Check.Throws<WasmLimitException>(() => instance.GetFunction("recurse").Invoke(), "recursion").Kind,
            "limit kind");
        Check.Equal(
            WasmLimitKind.CallDepth,
            Check.Throws<WasmLimitException>(() => instance.GetFunction("reenter").Invoke(), "recursion through the host").Kind,
            "limit kind");

        // Last, because it uses up the store's work budget.
        Check.Equal(
            WasmLimitKind.Work,
            Check.Throws<WasmLimitException>(() => instance.GetFunction("spin").Invoke(), "endless loop").Kind,
            "limit kind");

        WasmModule later = WasmModule.CompileAsync(WasmText.ToBinary("(module)")).GetAwaiter().GetResult();
        Check.Equal(0, later.Exports.Count, "CompileAsync");
    }
}

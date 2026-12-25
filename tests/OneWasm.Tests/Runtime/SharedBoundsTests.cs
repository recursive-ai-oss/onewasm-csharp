using System.Text;
using RecursiveAI.OneWasm.Runtime.Compiled;
using RecursiveAI.OneWasm.Runtime.Interpreter;
using RecursiveAI.OneWasm.Text;

namespace RecursiveAI.OneWasm.Tests.Runtime;

// A shared memory's array is longer than the memory. The bytes past the size are filled with a mark here, and
// every way of reaching memory is aimed at the end: none may read them or change them.
public class SharedBoundsTests
{
    private const int Page = WasmMemory.PageSize;
    private const byte Mark = 0xA7;

    private sealed record Access(string Name, int Width, string Body, bool Writes = false);

    private static readonly Access[] Accesses = [.. All()];

    private static IEnumerable<Access> All()
    {
        const string At = "local.get 0";
        const string Vector = "v128.const i64x2 -1 -1";

        foreach ((string op, int width) in new[]
        {
            ("i32.load", 4), ("i64.load", 8), ("f32.load", 4), ("f64.load", 8), ("i32.load8_s", 1), ("i32.load8_u", 1),
            ("i32.load16_s", 2), ("i32.load16_u", 2), ("i64.load8_s", 1), ("i64.load8_u", 1), ("i64.load16_s", 2),
            ("i64.load16_u", 2), ("i64.load32_s", 4), ("i64.load32_u", 4), ("v128.load", 16), ("v128.load8x8_s", 8),
            ("v128.load8x8_u", 8), ("v128.load16x4_s", 8), ("v128.load16x4_u", 8), ("v128.load32x2_s", 8),
            ("v128.load32x2_u", 8), ("v128.load8_splat", 1), ("v128.load16_splat", 2), ("v128.load32_splat", 4),
            ("v128.load64_splat", 8), ("v128.load32_zero", 4), ("v128.load64_zero", 8),
        })
        {
            yield return new Access(op, width, $"{At} {op} drop");

            // The same with the offset in the instruction.
            yield return new Access(op + " offset", width, $"local.get 0 i32.const 100 i32.sub {op} offset=100 drop");
        }

        foreach (int bits in new[] { 8, 16, 32, 64 })
        {
            yield return new Access($"v128.load{bits}_lane", bits / 8, $"{At} {Vector} v128.load{bits}_lane 0 drop");
            yield return new Access($"v128.store{bits}_lane", bits / 8, $"{At} {Vector} v128.store{bits}_lane 0", true);
        }

        yield return new Access("v128.store", 16, $"{At} {Vector} v128.store", true);
        foreach ((string op, string type, int width) in new[]
        {
            ("i32.store", "i32", 4), ("i64.store", "i64", 8), ("f32.store", "f32", 4), ("f64.store", "f64", 8),
            ("i32.store8", "i32", 1), ("i32.store16", "i32", 2), ("i64.store8", "i64", 1), ("i64.store16", "i64", 2),
            ("i64.store32", "i64", 4),
        })
        {
            // A constant and a computed value translate differently.
            yield return new Access(op, width, $"{At} {type}.const -1 {op}", true);
            string value = type switch
            {
                "i32" => "local.get 0",
                "i64" => "local.get 0 i64.extend_i32_u",
                _ => $"local.get 0 {type}.convert_i32_u",
            };
            yield return new Access(op + " computed", width, $"{At} {value} {op}", true);
        }

        foreach ((string type, string size, int width) in new[]
        {
            ("i32", "", 4), ("i64", "", 8), ("i32", "8", 1), ("i32", "16", 2), ("i64", "8", 1), ("i64", "16", 2),
            ("i64", "32", 4),
        })
        {
            string extend = size.Length == 0 ? "" : "_u";
            yield return new Access($"{type}.atomic.load{size}{extend}", width, $"{At} {type}.atomic.load{size}{extend} drop");
            yield return new Access($"{type}.atomic.store{size}", width, $"{At} {type}.const -1 {type}.atomic.store{size}", true);
            foreach (string kind in new[] { "add", "sub", "and", "or", "xor", "xchg", "cmpxchg" })
            {
                string op = $"{type}.atomic.rmw{size}.{kind}{extend}";
                string operands = kind == "cmpxchg" ? $"{type}.const 0 {type}.const -1" : $"{type}.const -1";
                yield return new Access(op, width, $"{At} {operands} {op} drop", true);
            }
        }

        yield return new Access("memory.atomic.notify", 4, $"{At} i32.const 1 memory.atomic.notify drop");
        yield return new Access("memory.atomic.wait32", 4, $"{At} i32.const 1 i64.const 0 memory.atomic.wait32 drop");
        yield return new Access("memory.atomic.wait64", 8, $"{At} i64.const 1 i64.const 0 memory.atomic.wait64 drop");
        yield return new Access("memory.fill", 8, $"{At} i32.const 1 i32.const 8 memory.fill", true);
        yield return new Access("memory.copy to", 8, $"{At} i32.const 0 i32.const 8 memory.copy", true);
        yield return new Access("memory.copy from", 8, $"i32.const 0 {At} i32.const 8 memory.copy");
        yield return new Access("memory.init", 8, $"{At} i32.const 0 i32.const 8 memory.init $d", true);
    }

    private static readonly WasmModule Module = WasmModule.Compile(WasmText.ToBinary(Text()));

    private static string Text()
    {
        var text = new StringBuilder("(module (import \"m\" \"m\" (memory 1 4 shared)) (data $d \"01234567\")\n");
        for (int i = 0; i < Accesses.Length; i++)
        {
            text.Append($"(func (export \"f{i}\") (param i32) {Accesses[i].Body})\n");
        }

        return text.Append("""
            (func (export "size") (result i32) memory.size)
            (func (export "grow") (param i32) (result i32) (memory.grow (local.get 0)))
            (func (export "loop") (param i32 i32) (result i32) (local i32)
              (loop $again
                (local.set 2 (i32.add (local.get 2) (i32.load8_u (local.get 0))))
                (br_if $again (local.tee 1 (i32.sub (local.get 1) (i32.const 1)))))
              local.get 2))
            """).ToString();
    }

    // Every mode, with the thresholds that make each compile at once what it compiles at all.
    private static WasmStore Store(string mode)
    {
        var store = new WasmStore
        {
            ExecutionMode = mode switch
            {
                "interpreter" => WasmExecutionMode.InterpreterOnly,
                "eager" => WasmExecutionMode.Eager,
                _ => WasmExecutionMode.Auto,
            },
        };
        store.CallThreshold = mode == "loops" ? int.MaxValue : 1;
        store.CompileLoopsAtOnce = mode == "loops";
        store.CompileInBackground = false;
        return store;
    }

    private static void MarkBeyond(WasmSharedMemory memory) => memory.Bytes.AsSpan(memory.Length).Fill(Mark);

    private static void AssertUntouched(WasmSharedMemory memory) =>
        Assert.Equal(-1, memory.Bytes.AsSpan(memory.Length).IndexOfAnyExcept(Mark));

    private static void CheckTheEnd(WasmInstance instance, WasmSharedMemory memory)
    {
        for (int i = 0; i < Accesses.Length; i++)
        {
            Access access = Accesses[i];
            WasmFunction function = instance.GetFunction($"f{i}");
            int length = memory.Length;

            // The last place it fits; then one and a width past it, which also keeps atomics aligned.
            function.Invoke(length - access.Width);
            foreach (int address in (ReadOnlySpan<int>)[length - access.Width + 1, length])
            {
                WasmTrapException trap = Assert.Throws<WasmTrapException>(() => function.Invoke(address));
                bool atomic = access.Name.Contains("atomic", StringComparison.Ordinal);
                Assert.True(
                    trap.Kind == WasmTrapKind.MemoryOutOfBounds
                        || (atomic && address % access.Width != 0 && trap.Kind == WasmTrapKind.UnalignedAtomic),
                    $"{access.Name} at {address}: {trap.Kind}");
            }

            AssertUntouched(memory);
            Assert.Null(function.Compiled);
        }

        Assert.Equal(memory.Length / Page, instance.Call("size").AsInt32());
    }

    [Theory]
    [InlineData("interpreter")]
    [InlineData("auto")]
    [InlineData("eager")]
    [InlineData("loops")]
    public void NothingReachesPastTheSizeAlsoAfterAnotherThreadGrows(string mode)
    {
        WasmStore store = Store(mode);
        WasmSharedMemory memory = store.CreateMemory(new WasmMemoryType(1, 4) { Shared = true }).Shared!;
        WasmInstance instance = store.Instantiate(Module, new WasmImports().Add("m", "m", store.ImportMemory(memory)));
        Assert.Equal(4 * Page, memory.Bytes.Length);
        MarkBeyond(memory);
        CheckTheEnd(instance, memory);

        Exception? error = null;
        var other = new Thread(() => error = Record.Exception(() => Assert.Equal(1, new WasmStore().ImportMemory(memory).Grow(1))));
        other.Start();
        other.Join();
        Assert.Null(error);
        MarkBeyond(memory);
        CheckTheEnd(instance, memory);

        // Growth by the running store itself, then a loop, which a compiled tier would take over.
        Assert.Equal(2, instance.Call("grow", 1).AsInt32());
        MarkBeyond(memory);
        CheckTheEnd(instance, memory);
        instance.Call("loop", memory.Length - 1, 100_000);
        Assert.Throws<WasmTrapException>(() => instance.Call("loop", memory.Length, 100_000));
        Assert.Null(instance.GetFunction("loop").Compiled);
    }

    [Theory]
    [InlineData("interpreter")]
    [InlineData("auto")]
    [InlineData("eager")]
    [InlineData("loops")]
    public void AnUnsharedModuleThatCallsIntoASharedOneDoesNotChangeThat(string mode)
    {
        WasmStore store = Store(mode);
        WasmSharedMemory memory = store.CreateMemory(new WasmMemoryType(1, 4) { Shared = true }).Shared!;
        WasmInstance shared = store.Instantiate(Module, new WasmImports().Add("m", "m", store.ImportMemory(memory)));
        int load = Array.FindIndex(Accesses, a => a.Name == "i32.load");
        int storing = Array.FindIndex(Accesses, a => a.Name == "i32.store");
        WasmInstance caller = Wat.Load(
            $$"""
            (module
              (type $at (func (param i32)))
              (import "s" "load" (func $load (type $at)))
              (import "s" "store" (func $store (type $at)))
              (memory 1)
              (table funcref (elem $load $store))
              (func (export "direct") (param i32 i32) (local i32)
                (loop $again
                  (call $load (local.get 0))
                  (call $store (local.get 0))
                  (i32.store (i32.const 0) (i32.load (i32.const 0)))
                  (br_if $again (i32.lt_u (local.tee 2 (i32.add (local.get 2) (i32.const 1))) (local.get 1)))))
              (func (export "indirect") (param i32 i32)
                (call_indirect (type $at) (local.get 0) (local.get 1))))
            """,
            new WasmImports()
                .Add("s", "load", shared.GetFunction($"f{load}"))
                .Add("s", "store", shared.GetFunction($"f{storing}")),
            store);

        for (int round = 0; round < 2; round++)
        {
            MarkBeyond(memory);
            int length = memory.Length;
            caller.Call("direct", length - 4, 100);
            caller.Call("indirect", length - 4, 0);
            caller.Call("indirect", length - 4, 1);
            Assert.Equal(WasmTrapKind.MemoryOutOfBounds, caller.Trap("direct", length - 3, 100));
            Assert.Equal(WasmTrapKind.MemoryOutOfBounds, caller.Trap("indirect", length - 3, 0));
            Assert.Equal(WasmTrapKind.MemoryOutOfBounds, caller.Trap("indirect", length - 3, 1));
            AssertUntouched(memory);
            Assert.Null(shared.GetFunction($"f{load}").Compiled);
            memory.Grow(1, store.Account);
        }

        Assert.Equal(mode is "auto" or "eager", caller.GetFunction("direct").Compiled is not null);
    }

    [Fact]
    public void TheCompilerItselfRefusesAModuleWithASharedMemory()
    {
        foreach (string memory in (string[])["(memory 1 1 shared)", "(import \"m\" \"m\" (memory 1 1 shared))"])
        {
            WasmModule module = WasmModule.Compile(WasmText.ToBinary($"(module {memory} (func (drop (i32.load (i32.const 0)))))"));
            FunctionCode code = Translator.Translate(module.Data, 0);
            Assert.Null(IlCompiler.Compile(module.Data, 0, code, -1));
        }
    }
}

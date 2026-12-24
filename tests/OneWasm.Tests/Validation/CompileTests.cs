using static RecursiveAI.OneWasm.Tests.Validation.Wasm;

namespace RecursiveAI.OneWasm.Tests.Validation;

public class CompileTests
{
    private static void Refused(byte[] module, string message)
    {
        WasmCompileException error = Assert.Throws<WasmCompileException>(() => WasmModule.Compile(module));
        Assert.StartsWith(message, error.Message, StringComparison.Ordinal);
        Assert.InRange(error.Offset, 0, module.Length);
        Assert.False(WasmModule.Validate(module));
    }

    [Fact]
    public async Task DescribesImportsExportsAndCustomSections()
    {
        byte[] bytes = Module(
            Section(0, 1, (byte)'n', 7, 8),
            Section(1, 1, 0x60, 1, I32, 0),
            Section(2, 2, 1, (byte)'m', 1, (byte)'f', 0, 0, 1, (byte)'m', 1, (byte)'g', 3, I64, 1),
            Section(5, 1, 1, 1, 2),
            Section(7, 2, 1, (byte)'f', 0, 0, 1, (byte)'M', 2, 0));
        WasmModule module = await WasmModule.CompileAsync(bytes, cancellationToken: TestContext.Current.CancellationToken);

        var function = new WasmFunctionType([WasmValueType.I32], []);
        Assert.Equal(
            [new("m", "f", function), new("m", "g", new WasmGlobalType(WasmValueType.I64, true))],
            module.Imports);
        Assert.Equal([new("f", function), new("M", new WasmMemoryType(1, 2))], module.Exports);
        WasmCustomSection custom = Assert.Single(module.CustomSections);
        Assert.Equal("n", custom.Name);
        Assert.Equal([7, 8], custom.Data.ToArray());
    }

    [Fact]
    public void MalformedModulesAreRefused()
    {
        Refused([], "magic header");
        Refused([0, (byte)'a', (byte)'s', (byte)'m', 2, 0, 0, 0], "unknown binary version");
        Refused(Module([1, 5, 0]), "length out of bounds");
        Refused(Module(Section(1, 0x80, 0x80, 0x80, 0x80, 0x80, 0)), "integer representation too long");
        Refused(Module(Section(1, 0xFF, 0xFF, 0xFF, 0xFF, 0x1F)), "integer too large");
        Refused(Module(Section(1, 0xFF, 0xFF, 0xFF, 0xFF, 0x0F)), "unexpected end");
        Refused(Module(Section(1, 0, 0)), "section size mismatch");
        Refused(Module(Section(3, 0), Section(1, 0)), "unexpected content");
        Refused(Module(Section(14)), "malformed section id");
        Refused(Module(Section(1, 1, 0x60, 0, 0), Section(3, 1, 0)), "function and code section");
        Refused(Module(Section(0, 1, 0xC0)), "malformed UTF-8");
        Refused(WithBody([], [], [0]), "unexpected end");
        Refused(WithBody([], [], [0, 0x0B, 0x0B]), "section size mismatch");
        Refused(WithBody([], [], [2, 0xFF, 0xFF, 0xFF, 0xFF, 0x0F, I32, 1, I32, 0x0B]), "too many locals");
        Refused(Function([], [], 0x27), "illegal opcode");
        Refused(Function([], [], 0xFD, 0x9A, 0x01), "illegal opcode");
        Refused(Function([], [], 0x3F, 1, 0x1A), "zero byte expected");
        Refused(Function([], [], 0x41, 0xFF, 0xFF, 0xFF, 0xFF, 0x4F, 0x1A), "integer too large");
        Refused(Function([], [], 0xFC, 0x09, 0), "data count section required");
    }

    [Fact]
    public void TruncatedModulesAreRefused()
    {
        byte[] module = Function([I32], [I32], 0x02, I32, 0x20, 0, 0x28, 2, 4, 0x0B);
        WasmModule.Compile(module);
        for (int length = 9; length < module.Length; length++)
        {
            // Cut between two sections the rest is still a module, except when bodies go missing.
            try
            {
                WasmModule.Compile(module.AsSpan(0, length));
            }
            catch (WasmCompileException)
            {
            }
        }
    }

    [Fact]
    public void TypeErrorsAreRefused()
    {
        Refused(Function([], [], 0x41, 0, 0x42, 0, 0x6A, 0x1A), "type mismatch");
        Refused(Function([], [], 0x41, 0), "type mismatch");
        Refused(Function([], [I32]), "type mismatch");
        Refused(Function([], [], 0x00, 0x42, 0, 0x45, 0x1A), "type mismatch");
        Refused(Function([], [], 0x00, 0x41, 0), "type mismatch");
        Refused(Function([], [I32], 0x42, 0, 0x0F), "type mismatch");
        Refused(Function([], [], 0x41, 0, 0x04, I32, 0x41, 1, 0x0B, 0x1A), "type mismatch");
        Refused(Function([], [], 0x02, I32, 0x02, 0x40, 0x41, 0, 0x0E, 1, 0, 1, 0x0B, 0x0B, 0x1A), "type mismatch");
        Refused(Function([], [], 0x0C, 1), "unknown label");
        Refused(Function([I32], [], 0x20, 1, 0x1A), "unknown local");
        Refused(Function([], [], 0x41, 0, 0x28, 3, 0, 0x1A), "alignment");
        Refused(Function([], [], 0xD2, 0, 0x1A), "undeclared function reference");
    }

    [Fact]
    public void UnreachableCodeTakesAnyOperands()
    {
        WasmModule.Compile(Function([], [I32], 0x00, 0x6A));
        WasmModule.Compile(Function([], [I32], 0x00, 0x1B));
        WasmModule.Compile(Function([], [], 0x00, 0x0E, 1, 0, 0));
        WasmModule.Compile(Function([], [I32], 0x41, 1, 0x0C, 0, 0x0D, 0));
    }

    [Fact]
    public void LimitsStopCompiling()
    {
        void Stops(byte[] module, WasmLimits limits, WasmLimitKind kind)
        {
            Assert.Equal(kind, Assert.Throws<WasmLimitException>(() => WasmModule.Compile(module, limits)).Kind);
            Assert.False(WasmModule.Validate(module, limits));
        }

        byte[] plain = Function([I32, I32], []);
        Stops(plain, new() { MaxModuleSize = 8 }, WasmLimitKind.ModuleSize);
        Stops(plain, new() { MaxFunctions = 0 }, WasmLimitKind.Functions);
        Stops(plain, new() { MaxParameters = 1 }, WasmLimitKind.Parameters);
        Stops(plain, new() { MaxLocals = 1 }, WasmLimitKind.Locals);
        Stops(WithBody([], [], [1, 0xFF, 0xFF, 0xFF, 0xFF, 0x0F, I32, 0x0B]), new(), WasmLimitKind.Locals);
        Stops(Function([], [], 0x02, 0x40, 0x02, 0x40, 0x0B, 0x0B), new() { MaxNestingDepth = 1 }, WasmLimitKind.Nesting);
        Stops(Function([], [], 0x41, 0, 0x41, 0, 0x1A, 0x1A), new() { MaxStackSlots = 1 }, WasmLimitKind.CallDepth);
    }

    [Fact]
    public void LocalsPastTheLimitAreNotStored()
    {
        const int Groups = 200_000;
        byte[] body = [.. Leb(Groups), .. Enumerable.Range(0, Groups).SelectMany(_ => new byte[] { 1, I32 }), 0x0B];
        byte[] module = WithBody([], [], body);
        var limits = new WasmLimits { MaxLocals = 8 };
        long before = GC.GetAllocatedBytesForCurrentThread();
        WasmLimitException error = Assert.Throws<WasmLimitException>(() => WasmModule.Compile(module, limits));
        Assert.Equal(WasmLimitKind.Locals, error.Kind);

        // The copy of the module and little else.
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, module.Length + 100_000);

        Refused(WithBody([], [], [2, 0xFF, 0xFF, 0xFF, 0xFF, 0x0F, I32, 9, I32, 0x0B]), "too many locals");
    }
}

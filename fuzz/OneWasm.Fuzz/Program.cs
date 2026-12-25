using System.Diagnostics;
using RecursiveAI.OneWasm;
using RecursiveAI.OneWasm.Binary;
using RecursiveAI.OneWasm.Fuzz;
using RecursiveAI.OneWasm.Runtime.Interpreter;
using RecursiveAI.OneWasm.Validation;

// Mutates modules, compiles them, and translates and runs what is accepted. Compiling may only throw
// WasmCompileException or WasmLimitException, and running only a WasmException. Compiling on several threads, or
// in pieces as the bytes arrive, must end as compiling whole on one does.
//   OneWasm.Fuzz <seconds> <random seed> [more seed modules: files or folders]...
// Or runs random valid modules in both tiers and compares (see TierFuzzer):
//   OneWasm.Fuzz tiers <seconds> <random seed>
if (args is ["tiers", var forSeconds, var fromSeed])
{
    return TierFuzzer.Run(
        TimeSpan.FromSeconds(int.Parse(forSeconds, System.Globalization.CultureInfo.InvariantCulture)),
        int.Parse(fromSeed, System.Globalization.CultureInfo.InvariantCulture));
}

if (args.Length < 2)
{
    Console.Error.WriteLine("usage: OneWasm.Fuzz <seconds> <random seed> [module files or folders]...");
    return 2;
}

TimeSpan duration = TimeSpan.FromSeconds(int.Parse(args[0], System.Globalization.CultureInfo.InvariantCulture));
int seed = int.Parse(args[1], System.Globalization.CultureInfo.InvariantCulture);
byte[][] seeds =
[
    .. Seeds.All(),
    .. args.Skip(2)
        .SelectMany(p => Directory.Exists(p) ? Directory.EnumerateFiles(p, "*.wasm") : [p])
        .Order(StringComparer.Ordinal)
        .Select(File.ReadAllBytes),
];

var random = new Random(seed);
var limits = new WasmLimits { MaxModuleSize = 16 << 20 };
foreach (byte[] module in Seeds.All())
{
    WasmModule.Compile(module);
}

var clock = Stopwatch.StartNew();
long runs = 0;
long accepted = 0;
long limited = 0;
long ran = 0;
while (clock.Elapsed < duration)
{
    byte[] input = Mutate(seeds[random.Next(seeds.Length)], seeds[random.Next(seeds.Length)], random);
    runs++;
    try
    {
        // Validating on several threads must end as validating on one does, down to the message.
        string one = Outcome(input, limits, 1);
        string several = Outcome(input, limits, 4);
        if (one != several)
        {
            throw new InvalidOperationException($"one thread: {one}\nfour threads: {several}");
        }

        string streamed = Streamed(input, limits, random);
        if (one != streamed)
        {
            throw new InvalidOperationException($"whole: {one}\nin pieces: {streamed}");
        }

        string background = Background(input, limits);
        if (one != background)
        {
            throw new InvalidOperationException($"whole: {one}\nin the background: {background}");
        }

        WasmModule module = WasmModule.Compile(input, limits);
        accepted++;

        // Translation decodes with a sink that wants every local; run that path as well.
        var sink = default(Checker);
        for (int i = module.Data.ImportedFunctionCount; i < module.Data.FunctionTypes.Length; i++)
        {
            BodyDecoder.Decode(module.Data, i, ref sink);
            Translator.Translate(module.Data, i);
        }

        ran += Run(module);
    }
    catch (WasmCompileException)
    {
    }
    catch (WasmLimitException)
    {
        limited++;
    }
    catch (Exception error)
    {
        string file = Path.GetFullPath($"crash-{seed}-{runs}.wasm");
        File.WriteAllBytes(file, input);
        Console.WriteLine($"FAILED after {runs} runs, input in {file}\n{error}");
        return 1;
    }
}

Console.WriteLine($"seed {seed}: {seeds.Length} seeds, {runs} runs, {accepted} accepted, {limited} stopped by a limit, {ran} calls run, no failures");
return 0;

// Instantiates a module with whatever it imports made up to match, and calls its exports with zeros, within small bounds.
static long Run(WasmModule module)
{
    var store = new WasmStore(new WasmLimits
    {
        MaxWork = 100_000,
        MaxCallDepth = 1_000,
        MaxStoreBytes = 64 << 20,
        MaxTableElements = 10_000,

        // A wait without a timeout is ended by the clock, as no other thread will notify it.
        MaxExecutionTime = TimeSpan.FromMilliseconds(200),
        MaxSharedMemoryReserve = 1 << 20,
    });
    long calls = 0;
    try
    {
        WasmExtern[] imports = [.. module.Imports.Select(i => i.Type switch
        {
            WasmFunctionType type => store.CreateFunction(type, (_, _, _) => { }),
            WasmMemoryType type => store.CreateMemory(type),
            WasmTableType type => store.CreateTable(type, WasmValue.Default(type.ElementType)),
            _ => (WasmExtern)store.CreateGlobal((WasmGlobalType)i.Type, WasmValue.Default(((WasmGlobalType)i.Type).ValueType)),
        })];
        WasmInstance instance = store.Instantiate(module, imports);
        foreach (WasmExport export in instance.Exports)
        {
            if (export.Value is WasmFunction function)
            {
                calls++;
                try
                {
                    function.Invoke([.. function.FunctionType.Parameters.Select(WasmValue.Default)]);
                }
                catch (WasmException)
                {
                }
            }
        }
    }
    catch (WasmException)
    {
    }

    return calls;
}

static string Outcome(byte[] bytes, WasmLimits limits, int threads)
{
    try
    {
        ModuleData data = ModuleParser.Parse(bytes, limits, default);
        ModuleValidator.Validate(data, threads, chunkBytes: 16, default);
        return "valid";
    }
    catch (WasmException error)
    {
        return error.GetType().Name + ": " + error.Message;
    }
}

static string Background(byte[] bytes, WasmLimits limits)
{
    try
    {
        WasmModule.CompileAsync(bytes, limits).GetAwaiter().GetResult();
        return "valid";
    }
    catch (WasmException error)
    {
        return error.GetType().Name + ": " + error.Message;
    }
}

// The bytes in pieces of random sizes, with pauses in which the workers may catch up.
static string Streamed(byte[] bytes, WasmLimits limits, Random random)
{
    var compiler = new WasmStreamingCompiler(limits);
    int largest = 1 << random.Next(12);
    for (int at = 0, count; at < bytes.Length; at += count)
    {
        count = Math.Min(1 + random.Next(largest), bytes.Length - at);
        compiler.Append(bytes.AsSpan(at, count));
        if (random.Next(64) == 0)
        {
            Thread.Yield();
        }
    }

    try
    {
        ModuleData data = compiler.FinishAsync().GetAwaiter().GetResult().Data;

        // A good module must not have needed compiling again in one piece.
        return !compiler.CompiledWhole && data.Bytes.AsSpan().SequenceEqual(bytes) ? "valid" : "valid, but not as it arrived";
    }
    catch (WasmException error)
    {
        return error.GetType().Name + ": " + error.Message;
    }
}

static byte[] Mutate(byte[] original, byte[] other, Random random)
{
    var bytes = new List<byte>(original);
    for (int changes = 1 + random.Next(4); changes > 0 && bytes.Count > 8; changes--)
    {
        // Mostly past the header, which has nothing to find.
        int at = 8 + random.Next(bytes.Count - 8);
        int length = Math.Min(1 + random.Next(random.Next(4) == 0 ? 200 : 4), bytes.Count - at);
        switch (random.Next(7))
        {
            case 0:
                bytes[at] ^= (byte)(1 << random.Next(8));
                break;
            case 1:
                bytes[at] = (byte)random.Next(256);
                break;
            case 2:
                bytes.RemoveRange(at, length);
                break;
            case 3:
                bytes.InsertRange(at, bytes.GetRange(at, length));
                break;
            case 4:
                int from = random.Next(other.Length);
                bytes.InsertRange(at, other.AsSpan(from, Math.Min(length, other.Length - from)));
                break;
            case 5:
                // A huge number where a count, size or index may be.
                bytes[at] = 0xFF;
                bytes.InsertRange(at + 1, [0xFF, 0xFF, 0xFF, (byte)random.Next(16)]);
                break;
            default:
                bytes.RemoveRange(at, bytes.Count - at);
                break;
        }
    }

    return [.. bytes];
}

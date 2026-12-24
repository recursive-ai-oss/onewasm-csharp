using System.Diagnostics;
using RecursiveAI.OneWasm;
using RecursiveAI.OneWasm.Fuzz;
using RecursiveAI.OneWasm.Validation;

// Mutates modules and compiles them; or, as "OneWasm.Fuzz tiers <seconds> <random seed>", runs random valid
// modules in both tiers (see TierFuzzer).
//
// Mutates modules and compiles them. Only WasmCompileException and WasmLimitException may come out.
//   OneWasm.Fuzz <seconds> <random seed> [more seed modules: files or folders]...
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
while (clock.Elapsed < duration)
{
    byte[] input = Mutate(seeds[random.Next(seeds.Length)], seeds[random.Next(seeds.Length)], random);
    runs++;
    try
    {
        WasmModule module = WasmModule.Compile(input, limits);
        accepted++;

        // Translation decodes with a sink that wants every local; run that path as well.
        var sink = default(Checker);
        for (int i = module.Data.ImportedFunctionCount; i < module.Data.FunctionTypes.Length; i++)
        {
            BodyDecoder.Decode(module.Data, i, ref sink);
        }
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

Console.WriteLine($"seed {seed}: {seeds.Length} seeds, {runs} runs, {accepted} accepted, {limited} stopped by a limit, no failures");
return 0;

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

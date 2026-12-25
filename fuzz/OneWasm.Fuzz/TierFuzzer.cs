using System.Diagnostics;
using System.Globalization;
using System.Runtime.Intrinsics;
using System.Text;
using RecursiveAI.OneWasm.Runtime.Compiled;

namespace RecursiveAI.OneWasm.Fuzz;

/// <summary>
/// Runs random valid modules in the interpreter, compiled from the start, and compiled from their loop headers.
/// Results, traps, limits, remaining work, memory and globals must be the same in all three.
/// </summary>
internal static class TierFuzzer
{
    private enum Tier
    {
        Interpreter,
        Eager,
        Loops,
    }

    public static int Run(TimeSpan duration, int firstSeed)
    {
        WasmStore.ThrowOnCompileFailure = true;
        IlCompiler.EmitAllAsUnoptimised = Environment.GetEnvironmentVariable("ONEWASM_UNOPTIMISED") == "1";
        var clock = Stopwatch.StartNew();
        int modules = 0;
        var ends = new SortedDictionary<string, int>(StringComparer.Ordinal);
        // A duration of zero runs the one seed, to reproduce a failure.
        for (int seed = firstSeed; seed == firstSeed || clock.Elapsed < duration; seed++)
        {
            byte[] bytes = new ModuleGenerator(new Random(seed)).Module();
            try
            {
                // A module for each tier: stores of one module share its compiled code.
                string interpreted = Outcome(WasmModule.Compile(bytes), seed, Tier.Interpreter, ends);
                foreach (Tier tier in (ReadOnlySpan<Tier>)[Tier.Eager, Tier.Loops])
                {
                    string other = Outcome(WasmModule.Compile(bytes), seed, tier, null);
                    if (other != interpreted)
                    {
                        return Fail(seed, bytes, $"{tier} differs\n--- interpreter\n{interpreted}--- {tier}\n{other}");
                    }
                }
            }
            catch (Exception error)
            {
                return Fail(seed, bytes, error.ToString());
            }

            modules++;
        }

        Console.WriteLine($"tiers from seed {firstSeed}: {modules} modules, no differences; calls ended: "
            + string.Join(", ", ends.Select(e => $"{e.Key} {e.Value}")));
        return 0;
    }

    private static int Fail(int seed, byte[] bytes, string message)
    {
        string file = Path.GetFullPath($"tiers-{seed}.wasm");
        File.WriteAllBytes(file, bytes);
        Console.WriteLine($"FAILED at seed {seed}, module in {file}\n{message}");
        return 1;
    }

    private static string Outcome(WasmModule module, int seed, Tier tier, SortedDictionary<string, int>? ends)
    {
        var store = new WasmStore(new WasmLimits { MaxCallDepth = 60 })
        {
            ExecutionMode = tier == Tier.Interpreter ? WasmExecutionMode.InterpreterOnly
                : tier == Tier.Eager ? WasmExecutionMode.Eager : WasmExecutionMode.Auto,
            CompileInBackground = false,
            CallThreshold = int.MaxValue,
            CompileLoopsAtOnce = true,
            CheckpointInterval = 97,
        };
        var log = new StringBuilder();
        int checkpoints = 0;
        store.Checkpoint = () => checkpoints++;
        WasmInstance? instance = null;
        int nested = 0;
        WasmFunction host = store.CreateFunction(
            new WasmFunctionType([WasmValueType.I32], [WasmValueType.I32]),
            (caller, arguments, results) =>
            {
                int value = arguments[0].AsInt32();
                if ((value & 7) == 6 && instance is not null)
                {
                    throw new WasmThrownException(instance.GetTag("t"), value);
                }

                if ((value & 3) == 0 && caller.Instance is { } from)
                {
                    from.GetMemory("m").Grow(1);
                }
                else if ((value & 3) == 1 && nested < 3 && instance is not null)
                {
                    nested++;
                    try
                    {
                        log.Append("  nested ").Append(Invoke(store, instance.GetFunction("f0"), new Random(value), ends)).Append('\n');
                    }
                    finally
                    {
                        nested--;
                    }
                }

                results[0] = value + 1;
            });
        try
        {
            instance = store.Instantiate(module, new WasmImports().Add("h", "h", host));
        }
        catch (WasmException error)
        {
            return error.Message + "\n";
        }

        var random = new Random(seed);
        foreach (WasmExport export in instance.Exports)
        {
            if (export.Value is WasmFunction function)
            {
                for (int i = 0; i < 2; i++)
                {
                    store.RemainingWork = 3000;
                    string result = Invoke(store, function, random, ends);
                    log.Append(export.Name).Append(' ').Append(result).Append(" work ").Append(store.RemainingWork).Append('\n');
                }
            }
            else if (export.Value is WasmGlobal global)
            {
                log.Append(export.Name).Append(' ').Append(global.Value).Append('\n');
            }
        }

        byte[] memory = instance.GetMemory("m").Buffer;
        ulong hash = 14695981039346656037;
        foreach (byte b in memory)
        {
            hash = (hash ^ b) * 1099511628211;
        }

        foreach (WasmExport export in instance.Exports)
        {
            if (export.Value is WasmGlobal global)
            {
                log.Append(export.Name).Append(" after ").Append(global.Value).Append('\n');
            }
        }

        log.Append(CultureInfo.InvariantCulture, $"memory {memory.Length} {hash:X} checkpoints {checkpoints}\n");
        return log.ToString();
    }

    private static string Invoke(WasmStore store, WasmFunction function, Random random, SortedDictionary<string, int>? ends)
    {
        WasmValue[] arguments =
        [
            .. function.FunctionType.Parameters.Select(t =>
                t == WasmValueType.I32 ? (WasmValue)(int)ModuleGenerator.Interesting(random)
                : t == WasmValueType.I64 ? (WasmValue)ModuleGenerator.Interesting(random)
                : t == WasmValueType.F32 ? (WasmValue)BitConverter.Int32BitsToSingle((int)ModuleGenerator.FloatBits(random, false))
                : t == WasmValueType.F64 ? BitConverter.Int64BitsToDouble(ModuleGenerator.FloatBits(random, true))
                : WasmValue.FromVector128(Vector128.Create(
                    ModuleGenerator.Interesting(random), ModuleGenerator.FloatBits(random, true)).AsByte())),
        ];
        string end;
        string text;
        try
        {
            text = string.Join(' ', function.Invoke(arguments));
            end = "returned";
        }
        catch (WasmTrapException trap)
        {
            text = end = trap.Kind.ToString();
        }
        catch (WasmLimitException limit)
        {
            text = end = limit.Kind.ToString();
        }
        catch (WasmThrownException thrown)
        {
            end = "threw";
            text = $"threw {thrown.Tag.TagType.Parameters.Length} {string.Join(' ', thrown.Values.ToArray())}";
        }

        if (ends is not null)
        {
            ends[end] = ends.GetValueOrDefault(end) + 1;
        }

        return text;
    }
}

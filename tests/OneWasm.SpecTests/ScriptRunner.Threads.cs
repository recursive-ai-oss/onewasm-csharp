namespace RecursiveAI.OneWasm.SpecTests;

// The threads proposal's script commands. "(thread $T (shared (module $M))? command...)" runs commands on a new
// thread, in a store of its own that sees only the shared memories of $M; "(wait $T)" joins it.
internal sealed partial class ScriptRunner
{
    private readonly Dictionary<string, (Thread Thread, List<string> Failures)> _threads = new(StringComparer.Ordinal);

    // Modules of the thread that started this one, by id.
    private readonly Dictionary<string, WasmInstance> _borrowed = new(StringComparer.Ordinal);

    private void Register(Node node)
    {
        Node? id = node.Items.Count > 2 ? node[2] : null;
        if (id?.Atom is { } name && _borrowed.TryGetValue(name, out WasmInstance? other))
        {
            _registered[node[1].Name()] = export =>
                other.TryGetExport(export, out WasmExtern? value) && value is WasmMemory { Shared: { } shared }
                    ? _store.ImportMemory(shared)
                    : null;
            return;
        }

        WasmInstance instance = Instance(id);
        _registered[node[1].Name()] = export => instance.TryGetExport(export, out WasmExtern? value) ? value : null;
    }

    private void StartThread(Node node)
    {
        var child = new ScriptRunner(script, legacy);
        int first = 2;
        if (node.Items.Count > first && node[first].Head == "shared")
        {
            string name = node[first][1][1].Atom!;
            // A nested thread may name a module its parent only borrowed.
            child._borrowed[name] = _borrowed.GetValueOrDefault(name) ?? Instance(node[first][1][1]);
            first++;
        }

        var failures = new List<string>();
        var thread = new Thread(() =>
        {
            // An exception that leaves a thread ends the process.
            try
            {
                foreach (Node command in node.Items.Skip(first))
                {
                    (Outcome outcome, string message) = child.Run(new Command(0, command));
                    if (outcome != Outcome.Passed)
                    {
                        failures.Add($"{command.Head}: {message}");
                    }
                }
            }
            catch (Exception error)
            {
                failures.Add(error.ToString());
            }
        });
        _threads[node[1].Atom!] = (thread, failures);
        thread.Start();
    }

    private void Join(string name)
    {
        (Thread thread, List<string> failures) = _threads[name];
        if (!thread.Join(TimeSpan.FromSeconds(30)))
        {
            throw new FailedException("the thread did not end");
        }

        if (failures.Count != 0)
        {
            throw new FailedException($"{failures.Count} failed in the thread; {failures[0]}");
        }
    }
}

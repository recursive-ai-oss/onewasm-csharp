using System.Globalization;
using System.Text;
using RecursiveAI.OneWasm.Text;

namespace RecursiveAI.OneWasm.SpecTests;

internal enum Outcome
{
    Passed,
    Failed,
    Skipped,
}

/// <summary>Thrown for a form the runner cannot express through the engine's API.</summary>
internal sealed class UnsupportedException(string message) : Exception(message);

/// <summary>Thrown when an assertion does not hold.</summary>
internal sealed class FailedException(string message) : Exception(message);

/// <summary>Runs the commands of one script, in one store.</summary>
internal sealed partial class ScriptRunner(Script script, bool legacy)
{
    private readonly WasmStore _store = new();
    private readonly Dictionary<string, WasmInstance> _instances = new(StringComparer.Ordinal);
    private readonly Dictionary<string, WasmModule> _definitions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Func<string, WasmExtern?>> _registered = new(StringComparer.Ordinal);
    private WasmInstance? _last;
    private WasmModule? _lastDefinition;

    public (Outcome Outcome, string Message) Run(Command command)
    {
        try
        {
            Execute(command.Node);
            return (Outcome.Passed, "");
        }
        catch (UnsupportedException e)
        {
            return (Outcome.Skipped, e.Message);
        }
        catch (FailedException e)
        {
            return (Outcome.Failed, e.Message);
        }
#pragma warning disable CA1031 // Whatever the engine throws is a failure of this command, not of the run.
        catch (Exception e)
#pragma warning restore CA1031
        {
            return (Outcome.Failed, $"{e.GetType().Name}: {e.Message}");
        }
    }

    private void Execute(Node node)
    {
        switch (node.Head)
        {
            case "module":
                ModuleCommand(node);
                break;
            case "register":
                Register(node);
                break;
            case "thread":
                StartThread(node);
                break;
            case "wait":
                Join(node[1].Atom!);
                break;
            case "invoke" or "get":
                Act(node);
                break;
            case "assert_return":
                AssertReturn(node);
                break;
            case "assert_return_canonical_nan":
                AssertNaN(Act(node[1]), canonical: true);
                break;
            case "assert_return_arithmetic_nan":
                AssertNaN(Act(node[1]), canonical: false);
                break;
            case "assert_trap":
                AssertTrap(node);
                break;
            case "assert_exhaustion":
                Expect<WasmLimitException>(() => Act(node[1]), e => e.Kind == WasmLimitKind.CallDepth);
                break;
            case "assert_exception":
                Expect<WasmException>(
                    () => Act(node[1]),
                    e => e is not (WasmTrapException or WasmLimitException or WasmCompileException or WasmLinkException));
                break;
            case "assert_invalid":
                {
                    // Text must parse: the module is wrong only by the rules of validation.
                    byte[] bytes = Binary(node[1]);
                    Expect<WasmCompileException>(() => WasmModule.Compile(bytes));
                    break;
                }

            case "assert_malformed":
                AssertMalformed(node[1]);
                break;
            case "assert_unlinkable":
                {
                    WasmModule module = WasmModule.Compile(Binary(node[1]));
                    Expect<WasmLinkException>(() => Instantiate(module));
                    break;
                }

            case "" or "type" or "rec" or "import" or "func" or "table" or "memory" or "global" or "tag" or "export" or "start"
                or "elem" or "data":
                _last = Instantiate(WasmModule.Compile(Encode(Source(node.Start, node.End))));
                break;
            default:
                throw new UnsupportedException($"unknown command {node.Head}");
        }
    }

    private string Source(int start, int end) => script.Text[start..end];

    private byte[] Encode(string text) => WasmText.ToBinary(text, null, legacy);

    // "(module definition? $id? ...)": where the content starts, and the id.
    private static (int Content, string? Id, bool Definition) Header(Node module)
    {
        int at = 1;
        bool definition = at < module.Items.Count && module[at].Atom == "definition";
        at += definition ? 1 : 0;
        string? id = at < module.Items.Count && module[at].IsId ? module[at++].Atom : null;
        return (at, id, definition);
    }

    // The bytes of a module in any of its three spellings.
    private byte[] Binary(Node module)
    {
        (int at, _, _) = Header(module);
        string? form = at < module.Items.Count ? module[at].Atom : null;
        if (form is "binary" or "quote")
        {
            var bytes = new ByteWriter();
            foreach (Node part in module.Items.Skip(at + 1))
            {
                bytes.Bytes(part.Bytes());
                if (form == "quote")
                {
                    bytes.Byte(' ');
                }
            }

            if (form == "binary")
            {
                return bytes.Span.ToArray();
            }

            string text;
            try
            {
                text = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes.Span);
            }
            catch (DecoderFallbackException)
            {
                throw new WasmCompileException("malformed UTF-8 encoding");
            }

            return Encode(text);
        }

        return Encode(at < module.Items.Count ? Source(module[at].Start, module.End - 1) : "");
    }

    private void AssertMalformed(Node module)
    {
        (int at, _, _) = Header(module);
        if (at < module.Items.Count && module[at].Atom == "binary")
        {
            byte[] bytes = Binary(module);
            Expect<WasmCompileException>(() => WasmModule.Compile(bytes));
        }
        else
        {
            // The text itself is wrong, so the parser has to say so; validation does not count.
            Expect<WasmCompileException>(() => Binary(module));
        }
    }

    private void ModuleCommand(Node node)
    {
        if (node.Items.Count > 1 && node[1].Atom == "instance")
        {
            // "(module instance $instance? $definition?)"
            WasmModule definition = node.Items.Count > 3
                ? _definitions.GetValueOrDefault(node[3].Atom!) ?? throw new FailedException("no such definition")
                : _lastDefinition ?? throw new FailedException("no definition");
            _last = null;
            _last = Instantiate(definition);
            if (node.Items.Count > 2)
            {
                _instances[node[2].Atom!] = _last;
            }

            return;
        }

        (_, string? id, bool isDefinition) = Header(node);

        // A module that fails to load must not leave the one before it in place.
        if (isDefinition)
        {
            _lastDefinition = null;
        }
        else
        {
            _last = null;
        }

        if (id is not null)
        {
            _instances.Remove(id);
            _definitions.Remove(id);
        }

        WasmModule module = WasmModule.Compile(Binary(node));
        _lastDefinition = module;
        if (id is not null)
        {
            _definitions[id] = module;
        }

        if (!isDefinition)
        {
            _last = Instantiate(module);
            if (id is not null)
            {
                _instances[id] = _last;
            }
        }
    }

    private WasmInstance Instance(Node? id) =>
        id is null
            ? _last ?? throw new FailedException("the module did not load")
            : _instances.GetValueOrDefault(id.Atom!) ?? throw new FailedException($"the module {id.Atom} did not load");

    // "(invoke $id? name const*)" or "(get $id? name)".
    private WasmValue[] Act(Node action)
    {
        int at = 1;
        Node? id = action[at].IsId ? action[at++] : null;
        string name = action[at++].Name();
        WasmInstance instance = Instance(id);
        if (action.Head == "get")
        {
            return [instance.GetGlobal(name).Value];
        }

        WasmValue[] arguments = [.. action.Items.Skip(at).Select(Argument)];
        return instance.GetFunction(name).Invoke(arguments);
    }

    private void AssertReturn(Node node)
    {
        WasmValue[] results = Act(node[1]);
        if (results.Length != node.Items.Count - 2)
        {
            throw new FailedException($"{results.Length} results, not {node.Items.Count - 2}");
        }

        for (int i = 0; i < results.Length; i++)
        {
            if (!Matches(node[i + 2], results[i]))
            {
                Node expected = node[i + 2];
                throw new FailedException($"got {results[i]}, expected {Source(expected.Start, expected.End)}");
            }
        }
    }

    private void AssertTrap(Node node)
    {
        string message = node[2].Name();
        if (node[1].Head == "module")
        {
            WasmModule module = WasmModule.Compile(Binary(node[1]));
            Expect<WasmTrapException>(() => Instantiate(module), e => TrapMatches(message, e.Kind));
        }
        else
        {
            Expect<WasmTrapException>(() => Act(node[1]), e => TrapMatches(message, e.Kind));
        }
    }

    // The scripts name the trap; messages not listed here accept any kind.
    private static bool TrapMatches(string message, WasmTrapKind kind)
    {
        (string Prefix, WasmTrapKind Kind)[] known =
        [
            ("unreachable", WasmTrapKind.Unreachable),
            ("out of bounds memory access", WasmTrapKind.MemoryOutOfBounds),
            ("out of bounds table access", WasmTrapKind.TableOutOfBounds),
            ("undefined", WasmTrapKind.UndefinedElement),
            ("uninitialized", WasmTrapKind.UninitializedElement),
            ("indirect call", WasmTrapKind.IndirectCallTypeMismatch),
            ("integer divide by zero", WasmTrapKind.IntegerDivideByZero),
            ("integer overflow", WasmTrapKind.IntegerOverflow),
            ("invalid conversion to integer", WasmTrapKind.InvalidConversionToInteger),
            ("null", WasmTrapKind.NullReference),
            ("cast failure", WasmTrapKind.CastFailure),
            ("out of bounds array access", WasmTrapKind.ArrayOutOfBounds),
        ];
        foreach ((string prefix, WasmTrapKind expected) in known)
        {
            if (message.StartsWith(prefix, StringComparison.Ordinal))
            {
                return kind == expected;
            }
        }

        return true;
    }

    private static void Expect<TException>(Action action, Func<TException, bool>? accept = null)
        where TException : Exception
    {
        try
        {
            action();
        }
        catch (TException e) when (accept is null || accept(e))
        {
            return;
        }

        throw new FailedException(string.Create(CultureInfo.InvariantCulture, $"no {typeof(TException).Name}"));
    }
}

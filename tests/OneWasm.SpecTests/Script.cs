using System.Text;
using RecursiveAI.OneWasm.Text;

namespace RecursiveAI.OneWasm.SpecTests;

/// <summary>An s-expression of a script: an atom, or a list of them.</summary>
internal sealed class Node
{
    public required int Start { get; init; }

    public required int End { get; set; }

    /// <summary>The word or string literal as written, or null for a list.</summary>
    public string? Atom { get; init; }

    public List<Node> Items { get; } = [];

    public Node this[int index] => Items[index];

    public string Head => Items.Count > 0 ? Items[0].Atom ?? "" : "";

    public bool IsString => Atom is ['"', ..];

    public bool IsId => Atom is ['$', ..];

    public byte[] Bytes()
    {
        var into = new ByteWriter();
        Lexer.DecodeString(Atom!, 0, Atom!.Length, into);
        return into.Span.ToArray();
    }

    public string Name() => Encoding.UTF8.GetString(Bytes());
}

/// <summary>One command of a <c>.wast</c> script.</summary>
/// <param name="Line">Where it starts, from 1.</param>
/// <param name="Node">The command, or a list of module fields written without <c>(module ...)</c>.</param>
internal sealed record Command(int Line, Node Node)
{
    /// <summary>Whether it counts in the totals when it succeeds.</summary>
    public bool IsAssertion => Node.Head.StartsWith("assert_", StringComparison.Ordinal) || Node.Head is "invoke" or "get";
}

internal sealed class Script
{
    // The words that can begin a module field.
    private static readonly HashSet<string> Fields =
        ["type", "rec", "import", "func", "table", "memory", "global", "tag", "export", "start", "elem", "data"];

    private Script(string text, List<Command> commands)
    {
        Text = text;
        Commands = commands;
    }

    public string Text { get; }

    public List<Command> Commands { get; }

    public static Script Parse(string text)
    {
        var top = new List<Node>();
        var open = new Stack<Node>();
        foreach (Token token in Lexer.Lex(text))
        {
            if (token.Kind == TokenKind.Open)
            {
                open.Push(new Node { Start = token.Start, End = token.Start });
            }
            else if (token.Kind == TokenKind.Close)
            {
                Node node = open.Pop();
                node.End = token.Start + 1;
                Add(node);
            }
            else if (token.Kind != TokenKind.End)
            {
                Add(new Node
                {
                    Start = token.Start,
                    End = token.Start + token.Length,
                    Atom = text.Substring(token.Start, token.Length),
                });
            }
        }

        var commands = new List<Command>();
        int line = 1;
        int counted = 0;
        for (int i = 0; i < top.Count; i++)
        {
            Node node = top[i];
            line += text.AsSpan(counted, node.Start - counted).Count('\n');
            counted = node.Start;
            if (Fields.Contains(node.Head))
            {
                // A script that is one module's fields.
                var fields = new Node { Start = node.Start, End = node.End };
                while (i + 1 < top.Count && Fields.Contains(top[i + 1].Head))
                {
                    fields.End = top[++i].End;
                }

                node = fields;
            }

            commands.Add(new Command(line, node));
        }

        return new Script(text, commands);

        void Add(Node node)
        {
            if (open.TryPeek(out Node? parent))
            {
                parent.Items.Add(node);
            }
            else
            {
                top.Add(node);
            }
        }
    }
}

using System.Text.Json.Nodes;
using Margo.Cloud.State.Core;

namespace Margo.Cloud.State.Tasks;

/// <summary>
/// <c>python3 request_state.py [--account A] [--state-dir D] COMMAND ...</c>: the manager's requests, their sub-tasks and
/// the replies they wait on, over <see cref="RequestStore"/>. Prints <c>canonical_json(result)</c>, or
/// <c>{"error": ..., "command": ...}</c> (plus <c>"code": "not_initialized"</c>) on stderr with exit status 2. Read
/// commands (<c>list</c>, <c>show</c>, <c>digest</c>, <c>due</c>) never initialize state.
/// </summary>
public sealed class RequestStateScript : IStateScript
{
    /// <summary>The first line of the module docstring (argparse description).</summary>
    public const string Doc = "Requests the user gave Margo, their sub-tasks and the replies they wait on.";

    /// <summary><c>INPUT_LIMIT</c>.</summary>
    private const int InputLimit = 65536;

    private static readonly string[] ReadOnlyCommands = ["list", "show", "digest", "due"];

    public string ScriptName => "request_state.py";

    public int Run(IReadOnlyList<string> args, TextReader stdin, TextWriter stdout, TextWriter stderr) =>
        StateScripts.RunGuarded(() => Main(args, stdin, stdout, stderr), stderr);

    /// <summary><c>parser()</c>.</summary>
    public PyArgumentParser Parser()
    {
        var root = new PyArgumentParser(ScriptName, Doc);
        StateStore.AddStateArguments(root);
        var commands = root.AddSubparsers(dest: "command", required: true);
        commands.AddParser("init", help: "explicitly initialize private request state");
        var command = commands.AddParser("record-id", help: "the request ID for a key, without opening storage");
        command.AddArgument("key");
        command = commands.AddParser("create", help: "record a request and its sub-tasks; replay-safe by key");
        command.AddArgument("key");
        command.AddArgument("--input", required: true);
        command = commands.AddParser("update", help: "change sub-tasks, add sub-tasks or add a note");
        command.AddArgument("id");
        command.AddArgument("--revision", type: PyArgType.Int, required: true);
        command.AddArgument("--input", required: true);
        command = commands.AddParser("reply", help: "match a received message to the sub-tasks waiting on its sender");
        command.AddArgument("--input", required: true);
        command = commands.AddParser("due", help: "replies past their follow-up time, not yet reminded about");
        command.AddArgument("--now");
        command = commands.AddParser("remind", help: "record that the user was reminded about a missing reply");
        command.AddArgument("id");
        command.AddArgument("task");
        command.AddArgument("--next");
        command = commands.AddParser("close", help: "close a request as done or cancelled");
        command.AddArgument("id");
        command.AddArgument("--revision", type: PyArgType.Int, required: true);
        command.AddArgument("--state", required: true);
        command.AddArgument("--summary", required: true);
        command = commands.AddParser("list", help: "read requests without initialization");
        command.AddArgument("--state", @default: "open");
        command.AddArgument("--limit", type: PyArgType.Int, @default: 20);
        command = commands.AddParser("show", help: "read one request and its recent events");
        command.AddArgument("id");
        command = commands.AddParser("digest", help: "a short text summary of the open requests");
        command.AddArgument("--limit", type: PyArgType.Int, @default: 10);
        return root;
    }

    /// <summary><c>load(path)</c>: at most 65537 characters from stdin (<c>-</c>) or the file, refused above 64 KiB, then
    /// <c>parse_json</c>.</summary>
    private static JsonNode? Load(string path, TextReader stdin)
    {
        var raw = path == "-" ? PyIO.ReadText(stdin, InputLimit + 1) : TaskStateScript.ReadFileText(PyPath.ExpandUser(path), InputLimit + 1);
        if (PyRepr.Length(raw) > InputLimit)
        {
            throw new StateError("request input exceeds 64 KiB of text");
        }

        return StateStore.ParseJson(raw);
    }

    /// <summary><c>main(argv)</c> without the process wrapper.</summary>
    internal int Main(IReadOnlyList<string> argv, TextReader stdin, TextWriter stdout, TextWriter stderr)
    {
        var args = Parser().ParseArgs(argv, stdout, stderr);
        var command = args.GetString("command")!;
        RequestStore? store = null;
        try
        {
            if (command == "record-id")
            {
                var identity = RequestStore.RequestIdentity(StateStore.ResolveAccount(args.GetString("account")), args.GetString("key"));
                PyIO.Print(stdout, StateStore.CanonicalJson(new JsonObject { ["id"] = identity }));
                return 0;
            }

            store = new RequestStore(args.GetString("account"), args.GetString("state_dir"), readOnly: ReadOnlyCommands.Contains(command));
            JsonObject result = command switch
            {
                "init" => new JsonObject { ["account"] = store.Account, ["schema_version"] = "1", ["initialized"] = true },
                "create" => store.Create(args.GetString("key"), Load(args.GetString("input")!, stdin)),
                "update" => store.Update(args.GetString("id"), args.GetInt("revision")!.Value, Load(args.GetString("input")!, stdin)),
                "reply" => store.Reply(Load(args.GetString("input")!, stdin)),
                "due" => store.Due(args.GetString("now")),
                "remind" => store.Remind(args.GetString("id"), args.GetString("task"), args.GetString("next")),
                "close" => store.CloseRequest(args.GetString("id"), args.GetInt("revision")!.Value, args.GetString("state"), args.GetString("summary")),
                "list" => store.List(args.GetString("state"), args.GetInt("limit")!.Value),
                "show" => store.Show(args.GetString("id")),
                _ => store.Digest(args.GetInt("limit")!.Value),
            };
            PyIO.Print(stdout, StateStore.CanonicalJson(result));
            return 0;
        }
        catch (Exception ex) when (ex is StateError or PyOSError or PySqliteError or PyUnicodeError)
        {
            var error = new JsonObject { ["error"] = ex.Message, ["command"] = command };
            if (ex is NotInitialized)
            {
                error["code"] = "not_initialized";
            }

            StateScripts.PrintError(stderr, StateStore.CanonicalJson(error));
            return 2;
        }
        finally
        {
            store?.Close();
        }
    }
}

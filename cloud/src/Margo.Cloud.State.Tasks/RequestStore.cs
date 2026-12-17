using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json.Nodes;
using Margo.Cloud.State.Core;
using Margo.Cloud.State.Work;

namespace Margo.Cloud.State.Tasks;

/// <summary>
/// Port of <c>request_state.RequestStore</c>: the requests the manager gave Margo, their sub-tasks and the replies they
/// wait on. Plans and progress only: obligations stay in the work ledger, exact outward actions and approvals in the
/// action desk, attempts in task runs. Nothing here sends anything or reaches the network. Method names follow the
/// Python ones; values are Python values as JSON nodes, and every input is checked with Python's exact types and
/// messages, in Python's order.
/// </summary>
public sealed class RequestStore : IDisposable
{
    /// <summary><c>KINDS</c>.</summary>
    public static readonly string[] Kinds = ["research", "message", "await_reply", "prepare", "report", "other"];

    /// <summary><c>TASK_STATES</c>.</summary>
    public static readonly string[] TaskStates = ["pending", "in_progress", "waiting", "done", "blocked", "skipped", "cancelled"];

    /// <summary><c>CLOSED_TASK</c>: sub-task states that no longer wait for anything.</summary>
    public static readonly string[] ClosedTask = ["done", "skipped", "cancelled"];

    /// <summary><c>CHANNELS</c>: where a request came from.</summary>
    public static readonly string[] Channels = ["teams", "email", "voice", "desktop"];

    /// <summary><c>CLOSE_STATES</c>.</summary>
    public static readonly string[] CloseStates = ["done", "cancelled"];

    /// <summary><c>LIST_STATES</c>.</summary>
    public static readonly string[] ListStates = ["open", "done", "cancelled", "all"];

    /// <summary><c>MAX_TASKS</c>.</summary>
    public const int MaxTasks = 25;

    /// <summary><c>MAX_NOTES</c>.</summary>
    public const int MaxNotes = 20;

    private static readonly string[] PlanKeys = ["title", "goal", "origin", "tasks"];
    private static readonly string[] TaskKeys = ["key", "title", "kind", "depends_on", "counterpart", "follow_up_at", "note"];
    private static readonly string[] ChangeKeys = ["key", "state", "result", "conversation", "follow_up_at", "counterpart"];
    private static readonly string[] UpdateKeys = ["tasks", "add_tasks", "note"];
    private static readonly string[] ReplyKeys = ["sender_id", "sender_address", "conversation", "message_ref", "excerpt", "received_at"];
    private static readonly string[] CounterpartKeys = ["name", "id", "address"];
    private static readonly string[] OriginKeys = ["channel", "ref"];
    private static readonly string[] Tables = ["request_events", "request_meta", "request_tasks", "requests"];
    private static readonly string[] SummaryKeys = ["id", "revision", "state", "title", "origin", "counts", "ready", "waiting_on", "created_at", "updated_at"];

    /// <summary><c>SCHEMA</c> (byte-identical text).</summary>
    public const string Schema = """

        CREATE TABLE IF NOT EXISTS request_meta (key TEXT PRIMARY KEY,value TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS requests (
         id TEXT PRIMARY KEY,account TEXT NOT NULL,content_hash TEXT NOT NULL,revision INTEGER NOT NULL,
         state TEXT NOT NULL,data TEXT NOT NULL,created_at TEXT NOT NULL,updated_at TEXT NOT NULL
        );
        CREATE TABLE IF NOT EXISTS request_tasks (
         request_id TEXT NOT NULL REFERENCES requests(id),task_key TEXT NOT NULL,position INTEGER NOT NULL,
         state TEXT NOT NULL,data TEXT NOT NULL,updated_at TEXT NOT NULL,PRIMARY KEY(request_id,task_key)
        );
        CREATE TABLE IF NOT EXISTS request_events (
         seq INTEGER PRIMARY KEY AUTOINCREMENT,request_id TEXT NOT NULL REFERENCES requests(id),
         revision INTEGER NOT NULL,event TEXT NOT NULL,data TEXT NOT NULL,created_at TEXT NOT NULL
        );

        """;

    private readonly bool _readOnly;

    /// <summary><c>RequestStore(account=None, state_root=None, read_only=False)</c>.</summary>
    public RequestStore(string? account = null, string? stateRoot = null, bool readOnly = false)
    {
        Account = StateStore.ResolveAccount(account);
        _readOnly = readOnly;
        Conn = StateStore.Connect(Account, stateRoot, readOnly: readOnly);
        try
        {
            Initialize();
        }
        catch
        {
            Conn.Close();
            throw;
        }
    }

    /// <summary>The store owner's principal.</summary>
    public string Account { get; }

    /// <summary>The account connection.</summary>
    public PyConnection Conn { get; }

    /// <summary><c>close()</c>.</summary>
    public void Close() => Conn.Close();

    public void Dispose() => Close();

    private T Transaction<T>(Func<T> body) => StateStore.Transaction(Conn, body, _readOnly);

    private void Transaction(Action body) => StateStore.Transaction(Conn, body, _readOnly);

    // ================================================================================ module functions

    /// <summary><c>text(value, field, maximum)</c>.</summary>
    public static string Text(JsonNode? value, string field, int maximum)
    {
        if (PyNode.AsString(value) is not { } text || PyRepr.Strip(text).Length == 0 || PyRepr.Length(text) > maximum)
        {
            throw new StateError(field + " must be a nonempty string of at most " + maximum.ToString(CultureInfo.InvariantCulture) + " characters");
        }

        return text;
    }

    private static string? Optional(JsonNode? value, string field, int maximum) => PyNode.IsNone(value) ? null : Text(value, field, maximum);

    private static string Stamp(JsonNode? value, string field)
    {
        if (PyNode.AsString(value) is not { } text)
        {
            throw new StateError(field + " must be an ISO-8601 datetime with an explicit timezone");
        }

        return StateStore.ValidateTimestamp(text);
    }

    private static JsonObject Obj(JsonNode? value, string field, string[] allowed, string[] required)
    {
        if (value is not JsonObject obj)
        {
            throw new StateError(field + " must be an object");
        }

        foreach (var (key, _) in obj)
        {
            if (!allowed.Contains(key, StringComparer.Ordinal))
            {
                throw new StateError(field + " accepts only " + string.Join(", ", allowed));
            }
        }

        foreach (var key in required)
        {
            if (!obj.ContainsKey(key))
            {
                throw new StateError(field + " requires " + key);
            }
        }

        return obj;
    }

    private static JsonNode? Get(JsonObject obj, string key) => obj.TryGetPropertyValue(key, out var value) ? value : null;

    private static bool OneOf(JsonNode? value, string[] options) => PyNode.AsString(value) is { } text && options.Contains(text, StringComparer.Ordinal);

    /// <summary><c>ascii_lower(value)</c>.</summary>
    public static string AsciiLower(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var c in value)
        {
            builder.Append(c is >= 'A' and <= 'Z' ? (char)(c + 32) : c);
        }

        return builder.ToString();
    }

    private static string TaskKey(JsonNode? value)
    {
        var key = Text(value, "task key", 64);
        var index = 0;
        foreach (var codePoint in PyRepr.CodePoints(key))
        {
            var ok = codePoint is >= 'a' and <= 'z' or >= '0' and <= '9' || (index > 0 && codePoint is '-' or '_');
            if (!ok)
            {
                throw new StateError("task key must be lowercase letters, digits, - and _, starting with a letter or digit");
            }

            index++;
        }

        return key;
    }

    private static JsonObject? Counterpart(JsonNode? value)
    {
        if (PyNode.IsNone(value))
        {
            return null;
        }

        var obj = Obj(value, "counterpart", CounterpartKeys, ["name"]);
        var name = Text(obj["name"], "counterpart name", 200);
        var id = Optional(Get(obj, "id"), "counterpart id", 200);
        var address = Optional(Get(obj, "address"), "counterpart address", 320);
        return new JsonObject { ["name"] = name, ["id"] = id, ["address"] = address };
    }

    private static JsonObject TaskDefinition(JsonNode? value, List<string> known)
    {
        var obj = Obj(value, "task", TaskKeys, ["key", "title", "kind"]);
        var key = TaskKey(obj["key"]);
        if (known.Contains(key, StringComparer.Ordinal))
        {
            throw new StateError("duplicate task key: " + key);
        }

        if (!OneOf(obj["kind"], Kinds))
        {
            throw new StateError("task kind must be one of " + string.Join(", ", Kinds));
        }

        var kind = PyNode.AsString(obj["kind"])!;
        var dependsNode = obj.TryGetPropertyValue("depends_on", out var given) ? given : new JsonArray();
        if (dependsNode is not JsonArray depends || depends.Count > MaxTasks)
        {
            throw new StateError("depends_on must be a list of earlier task keys");
        }

        var names = new List<string>();
        foreach (var item in depends)
        {
            if (PyNode.AsString(item) is not { } name || !known.Contains(name, StringComparer.Ordinal))
            {
                throw new StateError("depends_on must name earlier task keys");
            }

            names.Add(name);
        }

        if (names.Distinct(StringComparer.Ordinal).Count() != names.Count)
        {
            throw new StateError("depends_on must not repeat a task key");
        }

        var person = Counterpart(Get(obj, "counterpart"));
        var followUpNode = Get(obj, "follow_up_at");
        string? followUp = null;
        if (kind == "await_reply")
        {
            if (person is null)
            {
                throw new StateError("an await_reply task needs the counterpart it waits on");
            }

            followUp = PyNode.IsNone(followUpNode) ? null : Stamp(followUpNode, "follow_up_at");
        }
        else if (!PyNode.IsNone(followUpNode))
        {
            throw new StateError("only an await_reply task has follow_up_at");
        }

        var title = Text(obj["title"], "task title", 200);
        var note = Optional(Get(obj, "note"), "task note", 1000);
        return new JsonObject
        {
            ["key"] = key,
            ["title"] = title,
            ["kind"] = kind,
            ["depends_on"] = PyNode.StrList(names),
            ["counterpart"] = person,
            ["follow_up_at"] = followUp,
            ["note"] = note,
        };
    }

    /// <summary><c>plan(value)</c>: a validated, normalised request.</summary>
    public static JsonObject Plan(JsonNode? value)
    {
        var obj = Obj(value, "request", PlanKeys, PlanKeys);
        var origin = Obj(obj["origin"], "origin", OriginKeys, OriginKeys);
        if (!OneOf(origin["channel"], Channels))
        {
            throw new StateError("origin channel must be one of " + string.Join(", ", Channels));
        }

        if (obj["tasks"] is not JsonArray tasks || tasks.Count is < 1 or > MaxTasks)
        {
            throw new StateError("tasks must be a list of 1 to " + MaxTasks.ToString(CultureInfo.InvariantCulture) + " sub-tasks");
        }

        var known = new List<string>();
        var definitions = new JsonArray();
        foreach (var item in tasks)
        {
            var definition = TaskDefinition(item, known);
            known.Add(PyNode.AsString(definition["key"])!);
            definitions.Add(definition);
        }

        var title = Text(obj["title"], "title", 200);
        var goal = Text(obj["goal"], "goal", 2000);
        var channel = PyNode.AsString(origin["channel"])!;
        var reference = Text(origin["ref"], "origin ref", 500);
        return new JsonObject
        {
            ["title"] = title,
            ["goal"] = goal,
            ["origin"] = new JsonObject { ["channel"] = channel, ["ref"] = reference },
            ["tasks"] = definitions,
        };
    }

    /// <summary><c>request_identity(account, key)</c>.</summary>
    public static string RequestIdentity(string account, string? key)
    {
        Text(key, "request key", 500);
        return "req_" + WorkLedger.Digest(new JsonArray(account, key))[..32];
    }

    /// <summary><c>limit(value, field)</c>.</summary>
    public static BigInteger Limit(BigInteger value, string field)
    {
        if (value < 1 || value > 100)
        {
            throw new StateError(field + " must be between 1 and 100");
        }

        return value;
    }

    // ================================================================================ schema and rows

    private void Initialize()
    {
        Transaction(() =>
        {
            var tables = PyText.Sorted(Conn.Execute("SELECT name FROM sqlite_master WHERE type='table' AND name LIKE 'request%'")
                                           .Select(row => (string)row[0]!));
            var marker = Conn.Execute("SELECT value FROM margo_meta WHERE key='request_schema_version'").FetchOne();
            if (tables.Count == 0 && marker is null)
            {
                if (_readOnly)
                {
                    throw new NotInitialized("Request state is not initialized; record a request first.");
                }
            }
            else if (!tables.SequenceEqual(Tables, StringComparer.Ordinal) || marker is null || !PyObj.Eq(marker[0], "1"))
            {
                throw new StateError("incomplete or incompatible request schema; explicit recovery required");
            }

            if (!_readOnly)
            {
                foreach (var statement in Schema.Split(';'))
                {
                    if (PyRepr.Strip(statement).Length > 0)
                    {
                        Conn.Execute(statement);
                    }
                }

                Conn.Execute("INSERT OR IGNORE INTO request_meta VALUES('schema_version','1')");
                Conn.Execute("INSERT OR IGNORE INTO margo_meta VALUES('request_schema_version','1')");
            }
        });
    }

    private PyRow RequestRow(string? requestId)
    {
        if (requestId is null)
        {
            throw new StateError("unknown request");
        }

        return Conn.Execute("SELECT * FROM requests WHERE id=? AND account=?", requestId, Account).FetchOne()
               ?? throw new StateError("unknown request");
    }

    private List<PyRow> TaskRows(string requestId) =>
        Conn.Execute("SELECT * FROM request_tasks WHERE request_id=? ORDER BY position", requestId).FetchAll();

    private static JsonObject Parse(object? value) => (JsonObject)StateStore.ParseJson((string)value!)!;

    private static string Str(object? value) => (string)value!;

    private void Event(string requestId, string eventName, JsonObject data)
    {
        var now = StateStore.UtcNow();
        Conn.Execute("UPDATE requests SET revision=revision+1,updated_at=? WHERE id=?", now, requestId);
        var revision = RequestRow(requestId)["revision"];
        Conn.Execute("INSERT INTO request_events(request_id,revision,event,data,created_at) VALUES(?,?,?,?,?)",
                     requestId, revision, eventName, StateStore.CanonicalJson(data), now);
    }

    private void InsertTask(string requestId, int position, JsonObject definition, string now)
    {
        var data = new JsonObject
        {
            ["definition"] = PyNode.Copy(definition),
            ["result"] = null,
            ["conversation"] = null,
            ["asked_at"] = null,
            ["reminded_at"] = null,
            ["reply"] = null,
        };
        Conn.Execute("INSERT INTO request_tasks VALUES(?,?,?,?,?,?)",
                     requestId, PyNode.AsString(definition["key"]), (long)position, "pending", StateStore.CanonicalJson(data), now);
    }

    // ================================================================================ writes

    /// <summary><c>create(key, value)</c>: records a request and its sub-tasks; the same key and plan replays.</summary>
    public JsonObject Create(string? key, JsonNode? value)
    {
        var requestId = RequestIdentity(Account, key);
        var data = Plan(value);
        var content = WorkLedger.Digest(data);
        return Transaction(() =>
        {
            var existing = Conn.Execute("SELECT content_hash FROM requests WHERE id=?", requestId).FetchOne();
            if (existing is not null)
            {
                if (!PyObj.Eq(existing["content_hash"], content))
                {
                    throw new StateError("this request key already holds a different plan; update that request instead");
                }

                var replay = ShowCore(requestId);
                replay["created"] = false;
                return replay;
            }

            var now = StateStore.UtcNow();
            var stored = new JsonObject
            {
                ["title"] = PyNode.Copy(data["title"]),
                ["goal"] = PyNode.Copy(data["goal"]),
                ["origin"] = PyNode.Copy(data["origin"]),
                ["notes"] = new JsonArray(),
                ["summary"] = null,
            };
            Conn.Execute("INSERT INTO requests VALUES(?,?,?,?,?,?,?,?)",
                         requestId, Account, content, 0L, "open", StateStore.CanonicalJson(stored), now, now);
            var tasks = (JsonArray)data["tasks"]!;
            for (var position = 0; position < tasks.Count; position++)
            {
                InsertTask(requestId, position, (JsonObject)tasks[position]!, now);
            }

            Event(requestId, "created", new JsonObject { ["tasks"] = (long)tasks.Count });
            var result = ShowCore(requestId);
            result["created"] = true;
            return result;
        });
    }

    private PyRow OpenRow(string? requestId, BigInteger revision)
    {
        var row = RequestRow(requestId);
        if (!PyObj.Eq(row["state"], "open"))
        {
            throw new StateError("request is " + Str(row["state"]));
        }

        if ((long)row["revision"]! != revision)
        {
            throw new StateError("stale request revision; show the request again");
        }

        return row;
    }

    /// <summary><c>update(request_id, revision, value)</c>.</summary>
    public JsonObject Update(string? requestId, BigInteger revision, JsonNode? value)
    {
        var input = Obj(value, "update", UpdateKeys, []);
        if (input.Count == 0)
        {
            throw new StateError("update needs tasks, add_tasks or note");
        }

        return Transaction(() =>
        {
            var row = OpenRow(requestId, revision);
            var id = Str(row["id"]);
            var rows = TaskRows(id);
            var current = rows.ToDictionary(task => Str(task["task_key"]), StringComparer.Ordinal);
            var known = rows.Select(task => Str(task["task_key"])).ToList();
            var now = StateStore.UtcNow();
            var changed = new List<string>();
            var changesNode = input.TryGetPropertyValue("tasks", out var givenChanges) ? givenChanges : new JsonArray();
            if (changesNode is not JsonArray changes || changes.Count > MaxTasks)
            {
                throw new StateError("tasks must be a list of sub-task changes");
            }

            foreach (var item in changes)
            {
                var change = Obj(item, "task change", ChangeKeys, ["key"]);
                if (PyNode.AsString(change["key"]) is not { } key || !current.TryGetValue(key, out var task))
                {
                    throw new StateError("unknown task key");
                }

                if (changed.Contains(key, StringComparer.Ordinal))
                {
                    throw new StateError("a task may change once per update");
                }

                var data = Parse(task["data"]);
                var state = Str(task["state"]);
                if (change.TryGetPropertyValue("state", out var newState))
                {
                    if (!OneOf(newState, TaskStates))
                    {
                        throw new StateError("task state must be one of " + string.Join(", ", TaskStates));
                    }

                    state = PyNode.AsString(newState)!;
                }

                if (change.TryGetPropertyValue("result", out var result))
                {
                    data["result"] = Optional(result, "task result", 2000);
                }

                if (change.TryGetPropertyValue("conversation", out var conversation))
                {
                    data["conversation"] = Optional(conversation, "task conversation", 500);
                }

                var definition = (JsonObject)data["definition"]!;
                if (change.TryGetPropertyValue("follow_up_at", out var followUp))
                {
                    if (!PyNode.Is(definition["kind"], "await_reply"))
                    {
                        throw new StateError("only an await_reply task has follow_up_at");
                    }

                    definition["follow_up_at"] = PyNode.IsNone(followUp) ? null : Stamp(followUp, "follow_up_at");
                }

                if (change.TryGetPropertyValue("counterpart", out var counterpart))
                {
                    var person = Counterpart(counterpart);
                    if (PyNode.Is(definition["kind"], "await_reply") && person is null)
                    {
                        throw new StateError("an await_reply task needs the counterpart it waits on");
                    }

                    definition["counterpart"] = person;
                }

                if (state == "waiting" && PyNode.IsNone(data["asked_at"]))
                {
                    data["asked_at"] = now;
                }

                Conn.Execute("UPDATE request_tasks SET state=?,data=?,updated_at=? WHERE request_id=? AND task_key=?",
                             state, StateStore.CanonicalJson(data), now, id, key);
                changed.Add(key);
            }

            var additionsNode = input.TryGetPropertyValue("add_tasks", out var givenAdditions) ? givenAdditions : new JsonArray();
            if (additionsNode is not JsonArray additions || known.Count + additions.Count > MaxTasks)
            {
                throw new StateError("a request holds at most " + MaxTasks.ToString(CultureInfo.InvariantCulture) + " sub-tasks");
            }

            var added = new List<string>();
            foreach (var item in additions)
            {
                var definition = TaskDefinition(item, known);
                var key = PyNode.AsString(definition["key"])!;
                InsertTask(id, known.Count, definition, now);
                known.Add(key);
                added.Add(key);
            }

            var noted = input.ContainsKey("note");
            if (noted)
            {
                var stored = Parse(row["data"]);
                var notes = ((JsonArray)stored["notes"]!).Select(PyNode.Copy).ToList();
                notes.Add(new JsonObject { ["at"] = now, ["text"] = Text(input["note"], "note", 1000) });
                stored["notes"] = new JsonArray([.. notes.Skip(Math.Max(0, notes.Count - MaxNotes))]);
                Conn.Execute("UPDATE requests SET data=? WHERE id=?", StateStore.CanonicalJson(stored), id);
            }

            Event(id, "updated", new JsonObject
            {
                ["added"] = PyNode.StrList(added),
                ["changed"] = PyNode.StrList(changed),
                ["note"] = noted,
            });
            return ShowCore(id);
        });
    }

    /// <summary><c>close_request(request_id, revision, state, summary)</c>.</summary>
    public JsonObject CloseRequest(string? requestId, BigInteger revision, string? state, string? summary)
    {
        if (state is null || !CloseStates.Contains(state, StringComparer.Ordinal))
        {
            throw new StateError("a request closes as done or cancelled");
        }

        var text = Text(summary, "summary", 2000);
        return Transaction(() =>
        {
            var row = OpenRow(requestId, revision);
            var id = Str(row["id"]);
            var now = StateStore.UtcNow();
            var cancelled = new List<string>();
            if (state == "cancelled")
            {
                foreach (var task in TaskRows(id))
                {
                    if (!ClosedTask.Contains(Str(task["state"]), StringComparer.Ordinal))
                    {
                        Conn.Execute("UPDATE request_tasks SET state='cancelled',updated_at=? WHERE request_id=? AND task_key=?",
                                     now, id, task["task_key"]);
                        cancelled.Add(Str(task["task_key"]));
                    }
                }
            }

            var stored = Parse(row["data"]);
            stored["summary"] = text;
            Conn.Execute("UPDATE requests SET state=?,data=? WHERE id=?", state, StateStore.CanonicalJson(stored), id);
            Event(id, "closed", new JsonObject { ["state"] = state, ["cancelled_tasks"] = PyNode.StrList(cancelled) });
            return ShowCore(id);
        });
    }

    private sealed record Waiting(string RequestId, string RequestData, string TaskKey, JsonObject Data);

    /// <summary><c>_waiting()</c>: await_reply sub-tasks of open requests marked waiting (the ask went out), oldest request first.</summary>
    private List<Waiting> WaitingTasks()
    {
        var rows = Conn.Execute("SELECT r.id AS request_id,r.data AS request_data,t.task_key,t.state,t.data FROM requests r "
                                + "JOIN request_tasks t ON t.request_id=r.id WHERE r.account=? AND r.state='open' "
                                + "ORDER BY r.created_at,r.id,t.position", Account).FetchAll();
        var waiting = new List<Waiting>();
        foreach (var row in rows)
        {
            if (Str(row["state"]) != "waiting")
            {
                continue;
            }

            var data = Parse(row["data"]);
            if (PyNode.Is(data["definition"]!["kind"], "await_reply"))
            {
                waiting.Add(new Waiting(Str(row["request_id"]), Str(row["request_data"]), Str(row["task_key"]), data));
            }
        }

        return waiting;
    }

    /// <summary><c>reply(value)</c>: matches a received message to the sub-tasks waiting on its sender.</summary>
    public JsonObject Reply(JsonNode? value)
    {
        var input = Obj(value, "reply", ReplyKeys, ["message_ref", "received_at"]);
        var senderId = Optional(Get(input, "sender_id"), "sender_id", 200);
        var address = Optional(Get(input, "sender_address"), "sender_address", 320);
        var conversation = Optional(Get(input, "conversation"), "conversation", 500);
        if (senderId is null && address is null && conversation is null)
        {
            throw new StateError("a reply needs sender_id, sender_address or conversation");
        }

        var messageRef = Text(input["message_ref"], "message_ref", 500);
        var excerpt = Optional(Get(input, "excerpt"), "excerpt", 1000);
        var received = Stamp(input["received_at"], "received_at");
        return Transaction(() =>
        {
            var seen = Conn.Execute("SELECT e.data FROM request_events e JOIN requests r ON r.id=e.request_id "
                                    + "WHERE r.account=? AND e.event='reply' ORDER BY e.seq", Account).FetchAll();
            if (seen.Any(row => PyNode.AsString(Parse(row["data"])["message_ref"]) == messageRef))
            {
                return new JsonObject { ["matched"] = new JsonArray(), ["message_ref"] = messageRef, ["replayed"] = true };
            }

            var matched = new JsonArray();
            foreach (var waiting in WaitingTasks())
            {
                var definition = (JsonObject)waiting.Data["definition"]!;
                var person = (JsonObject)definition["counterpart"]!;
                var personId = PyNode.AsString(person["id"]);
                var personAddress = PyNode.AsString(person["address"]);
                var hit = (senderId is not null && personId == senderId)
                          || (address is not null && personAddress is not null && AsciiLower(personAddress) == AsciiLower(address))
                          || (conversation is not null && personId is null && personAddress is null
                              && PyNode.AsString(waiting.Data["conversation"]) == conversation);
                if (!hit)
                {
                    continue;
                }

                var requestData = Parse(waiting.RequestData);
                matched.Add(new JsonObject
                {
                    ["request_id"] = waiting.RequestId,
                    ["request_title"] = PyNode.Copy(requestData["title"]),
                    ["task_key"] = waiting.TaskKey,
                    ["task_title"] = PyNode.Copy(definition["title"]),
                    ["counterpart"] = PyNode.Copy(person),
                });
            }

            foreach (var match in matched)
            {
                var requestId = PyNode.AsString(match!["request_id"])!;
                var key = PyNode.AsString(match["task_key"])!;
                var task = Conn.Execute("SELECT data FROM request_tasks WHERE request_id=? AND task_key=?", requestId, key).FetchOne()!;
                var data = Parse(task["data"]);
                data["reply"] = new JsonObject { ["message_ref"] = messageRef, ["excerpt"] = excerpt, ["received_at"] = received };
                Conn.Execute("UPDATE request_tasks SET state='done',data=?,updated_at=? WHERE request_id=? AND task_key=?",
                             StateStore.CanonicalJson(data), StateStore.UtcNow(), requestId, key);
                Event(requestId, "reply", new JsonObject { ["task"] = key, ["message_ref"] = messageRef });
            }

            return new JsonObject { ["matched"] = matched, ["message_ref"] = messageRef, ["replayed"] = false };
        });
    }

    /// <summary><c>due(now=None)</c>: replies past their follow-up time that the manager was not yet reminded about.</summary>
    public JsonObject Due(string? now = null)
    {
        var at = now is null ? StateStore.UtcNow() : Stamp(now, "now");
        return Transaction(() =>
        {
            var due = new JsonArray();
            foreach (var waiting in WaitingTasks())
            {
                var definition = (JsonObject)waiting.Data["definition"]!;
                var followUp = PyNode.AsString(definition["follow_up_at"]);
                var reminded = PyNode.AsString(waiting.Data["reminded_at"]);
                if (followUp is null || string.CompareOrdinal(followUp, at) > 0
                    || (reminded is not null && string.CompareOrdinal(reminded, followUp) >= 0))
                {
                    continue;
                }

                due.Add(new JsonObject
                {
                    ["request_id"] = waiting.RequestId,
                    ["request_title"] = PyNode.Copy(Parse(waiting.RequestData)["title"]),
                    ["task_key"] = waiting.TaskKey,
                    ["task_title"] = PyNode.Copy(definition["title"]),
                    ["counterpart"] = PyNode.Copy(definition["counterpart"]),
                    ["asked_at"] = PyNode.Copy(waiting.Data["asked_at"]),
                    ["follow_up_at"] = followUp,
                    ["reminded_at"] = reminded,
                });
            }

            return new JsonObject { ["due"] = due, ["now"] = at };
        });
    }

    /// <summary><c>remind(request_id, key, next_at=None)</c>.</summary>
    public JsonObject Remind(string? requestId, string? key, string? nextAt = null)
    {
        var next = nextAt is null ? null : Stamp(nextAt, "next");
        return Transaction(() =>
        {
            var row = RequestRow(requestId);
            if (!PyObj.Eq(row["state"], "open"))
            {
                throw new StateError("request is " + Str(row["state"]));
            }

            var id = Str(row["id"]);
            var task = Conn.Execute("SELECT * FROM request_tasks WHERE request_id=? AND task_key=?", id, key).FetchOne()
                       ?? throw new StateError("unknown task key");
            var data = Parse(task["data"]);
            var definition = (JsonObject)data["definition"]!;
            if (!PyNode.Is(definition["kind"], "await_reply") || ClosedTask.Contains(Str(task["state"]), StringComparer.Ordinal))
            {
                throw new StateError("only an open await_reply task can be reminded about");
            }

            var now = StateStore.UtcNow();
            data["reminded_at"] = now;
            if (next is not null)
            {
                definition["follow_up_at"] = next;
            }

            Conn.Execute("UPDATE request_tasks SET data=?,updated_at=? WHERE request_id=? AND task_key=?",
                         StateStore.CanonicalJson(data), now, id, key);
            Event(id, "reminded", new JsonObject { ["task"] = key, ["next"] = next });
            return new JsonObject
            {
                ["request_id"] = id,
                ["task_key"] = key,
                ["reminded_at"] = now,
                ["follow_up_at"] = PyNode.Copy(definition["follow_up_at"]),
            };
        });
    }

    // ================================================================================ reads

    private JsonObject ShowCore(string? requestId)
    {
        var row = RequestRow(requestId);
        var id = Str(row["id"]);
        var stored = Parse(row["data"]);
        var rows = TaskRows(id);
        var states = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var task in rows)
        {
            states[Str(task["task_key"])] = Str(task["state"]);
        }

        var tasks = new JsonArray();
        var counts = new JsonObject();
        var ready = new List<string>();
        var waitingOn = new List<string>();
        foreach (var task in rows)
        {
            var data = Parse(task["data"]);
            var definition = (JsonObject)data["definition"]!;
            var state = Str(task["state"]);
            var key = PyNode.AsString(definition["key"])!;
            counts[state] = (counts.TryGetPropertyValue(state, out var seen) ? (long)seen! : 0L) + 1;
            var isReady = state == "pending"
                          && ((JsonArray)definition["depends_on"]!).All(name => states[PyNode.AsString(name)!] is "done" or "skipped");
            if (isReady)
            {
                ready.Add(key);
            }

            if (PyNode.Is(definition["kind"], "await_reply") && !ClosedTask.Contains(state, StringComparer.Ordinal))
            {
                waitingOn.Add(PyNode.AsString(definition["counterpart"]!["name"])!);
            }

            tasks.Add(new JsonObject
            {
                ["key"] = key,
                ["title"] = PyNode.Copy(definition["title"]),
                ["kind"] = PyNode.Copy(definition["kind"]),
                ["state"] = state,
                ["depends_on"] = PyNode.Copy(definition["depends_on"]),
                ["counterpart"] = PyNode.Copy(definition["counterpart"]),
                ["follow_up_at"] = PyNode.Copy(definition["follow_up_at"]),
                ["note"] = PyNode.Copy(definition["note"]),
                ["result"] = PyNode.Copy(data["result"]),
                ["conversation"] = PyNode.Copy(data["conversation"]),
                ["asked_at"] = PyNode.Copy(data["asked_at"]),
                ["reminded_at"] = PyNode.Copy(data["reminded_at"]),
                ["reply"] = PyNode.Copy(data["reply"]),
                ["ready"] = isReady,
                ["updated_at"] = PyNode.FromSql(task["updated_at"]),
            });
        }

        return new JsonObject
        {
            ["id"] = id,
            ["revision"] = PyNode.FromSql(row["revision"]),
            ["state"] = PyNode.FromSql(row["state"]),
            ["title"] = PyNode.Copy(stored["title"]),
            ["goal"] = PyNode.Copy(stored["goal"]),
            ["origin"] = PyNode.Copy(stored["origin"]),
            ["notes"] = PyNode.Copy(stored["notes"]),
            ["summary"] = PyNode.Copy(stored["summary"]),
            ["tasks"] = tasks,
            ["counts"] = counts,
            ["ready"] = PyNode.StrList(ready),
            ["waiting_on"] = PyNode.StrList(waitingOn),
            ["created_at"] = PyNode.FromSql(row["created_at"]),
            ["updated_at"] = PyNode.FromSql(row["updated_at"]),
        };
    }

    /// <summary><c>show(request_id)</c>: the request, its sub-tasks and its latest 50 events.</summary>
    public JsonObject Show(string? requestId) => Transaction(() =>
    {
        var result = ShowCore(requestId);
        var events = new JsonArray();
        foreach (var row in Conn.Execute("SELECT * FROM request_events WHERE request_id=? ORDER BY seq DESC LIMIT 50", requestId).FetchAll())
        {
            events.Add(new JsonObject
            {
                ["revision"] = PyNode.FromSql(row["revision"]),
                ["event"] = PyNode.FromSql(row["event"]),
                ["data"] = StateStore.ParseJson(Str(row["data"])),
                ["at"] = PyNode.FromSql(row["created_at"]),
            });
        }

        result["events"] = events;
        return result;
    });

    private List<string> Ids(string state, BigInteger count)
    {
        var rows = state == "all"
            ? Conn.Execute("SELECT id FROM requests WHERE account=? ORDER BY created_at DESC,id LIMIT ?", Account, (long)count)
            : Conn.Execute("SELECT id FROM requests WHERE account=? AND state=? ORDER BY created_at DESC,id LIMIT ?", Account, state, (long)count);
        return rows.Select(row => Str(row["id"])).ToList();
    }

    /// <summary><c>list(state="open", count=20)</c>.</summary>
    public JsonObject List(string? state = "open", BigInteger? count = null)
    {
        if (state is null || !ListStates.Contains(state, StringComparer.Ordinal))
        {
            throw new StateError("state must be one of " + string.Join(", ", ListStates));
        }

        var limit = Limit(count ?? 20, "list limit");
        return Transaction(() =>
        {
            var requests = new JsonArray();
            foreach (var id in Ids(state, limit))
            {
                var item = ShowCore(id);
                var summary = new JsonObject();
                foreach (var key in SummaryKeys)
                {
                    summary[key] = PyNode.Copy(item[key]);
                }

                requests.Add(summary);
            }

            return new JsonObject { ["requests"] = requests, ["state"] = state };
        });
    }

    /// <summary><c>digest(count=10)</c>: one line per open request, newest first, for a turn's or a call's context.</summary>
    public JsonObject Digest(BigInteger? count = null)
    {
        var limit = Limit(count ?? 10, "digest limit");
        return Transaction(() =>
        {
            var lines = new List<string>();
            foreach (var id in Ids("open", limit))
            {
                var item = ShowCore(id);
                var tasks = ((JsonArray)item["tasks"]!).Select(task => (JsonObject)task!).ToList();
                var done = tasks.Count(task => PyNode.AsString(task["state"]) is "done" or "skipped");
                var line = "- " + PyNode.AsString(item["title"]) + " [" + id + "] from " + PyNode.AsString(item["origin"]!["channel"]) + " on "
                           + PyNode.AsString(item["created_at"])![..10] + ": " + done.ToString(CultureInfo.InvariantCulture) + " of "
                           + tasks.Count.ToString(CultureInfo.InvariantCulture) + " sub-tasks done";
                var waitingOn = ((JsonArray)item["waiting_on"]!).Select(name => PyNode.AsString(name)!).ToList();
                if (waitingOn.Count > 0)
                {
                    line += "; waiting on " + string.Join(", ", waitingOn);
                }

                var followUps = PyText.Sorted(tasks.Where(task => PyNode.Is(task["kind"], "await_reply")
                                                                  && !ClosedTask.Contains(PyNode.AsString(task["state"])!, StringComparer.Ordinal)
                                                                  && PyNode.AsString(task["follow_up_at"]) is not null)
                                                   .Select(task => PyNode.AsString(task["follow_up_at"])!));
                if (followUps.Count > 0)
                {
                    line += "; follow up from " + followUps[0][..16].Replace('T', ' ') + " UTC";
                }

                var titles = tasks.Where(task => task["ready"]!.GetValue<bool>())
                                  .Select(task => PyNode.AsString(task["title"])!).ToList();
                if (titles.Count > 0)
                {
                    line += "; next: " + string.Join("; ", titles);
                }

                lines.Add(line);
            }

            var text = lines.Count > 0
                ? "Open requests (" + lines.Count.ToString(CultureInfo.InvariantCulture) + "):\n" + string.Join("\n", lines)
                : "No open requests.";
            return new JsonObject { ["count"] = (long)lines.Count, ["text"] = text };
        });
    }
}

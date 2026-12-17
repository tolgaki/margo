using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Margo.Cloud.State.Core;
using Margo.Cloud.State.Tasks;

namespace Margo.Cloud.Orchestrator;

/// <summary>
/// The manager's requests (<see cref="RequestStore"/>, the port of <c>request_state.py</c>) as the orchestrator uses them
/// directly: the digest a turn, an email run or a call starts with, a reply matched to the sub-tasks waiting on its
/// sender, and the follow-ups that are due. Every call runs against the local copy of the account's state, so only
/// inside the state lease, and off the request thread. The model keeps the requests with <c>margo-state
/// request_state.py</c>; nothing here decides what a request needs.
/// </summary>
internal static class Requests
{
    /// <summary>The most open requests a digest lists.</summary>
    public const int DigestLimit = 10;

    /// <summary>The most overdue replies one follow-up note lists; the rest wait for the next pass.</summary>
    public const int MaxFollowUpsPerPass = 8;

    /// <summary>The longest part of a reply kept as its excerpt.</summary>
    public const int ExcerptChars = 500;

    /// <summary>What a digest says when no request was ever recorded.</summary>
    public const string NoRequests = "No open requests.";

    /// <summary>The open requests, one line each (<c>request_state.py digest</c>); <see cref="NoRequests"/> before the
    /// first request created the schema.</summary>
    public static string Digest(string account, string stateRoot)
    {
        try
        {
            using var store = new RequestStore(account, stateRoot, readOnly: true);
            return PyNode.AsString(store.Digest(DigestLimit)["text"]) ?? NoRequests;
        }
        catch (NotInitialized)
        {
            return NoRequests;
        }
    }

    /// <summary><see cref="Digest"/>, or a line saying the records could not be read (never an empty-looking answer).</summary>
    public static string SafeDigest(string account, string stateRoot)
    {
        try
        {
            return Digest(account, stateRoot);
        }
        catch (Exception exc) when (exc is StateError or PySqliteError or PyOSError)
        {
            return Unreadable;
        }
    }

    /// <summary>What <see cref="SafeDigest"/> says when the records could not be read.</summary>
    public const string Unreadable = "Your request records could not be read just now; say so if asked about a request.";

    /// <summary>
    /// Records a message someone sent Margo against the open sub-tasks waiting on that sender (by directory ID) or, for a
    /// person recorded without one, on that conversation (<c>request_state.py reply</c>). Returns the matches; none
    /// before any request exists, and then the store is not created.
    /// </summary>
    public static JsonArray RecordReply(string account, string stateRoot, InboundEvent inbound, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(inbound);
        if (string.IsNullOrEmpty(inbound.SenderId) && string.IsNullOrEmpty(inbound.ConversationId))
        {
            return [];
        }

        try
        {
            using var probe = new RequestStore(account, stateRoot, readOnly: true);
        }
        catch (NotInitialized)
        {
            return [];
        }

        using var store = new RequestStore(account, stateRoot);
        var text = PyRepr.Strip(inbound.Text ?? "");
        var reply = new JsonObject
        {
            ["sender_id"] = string.IsNullOrEmpty(inbound.SenderId) ? null : Cut(inbound.SenderId, 200),
            ["conversation"] = Conversation(inbound.ConversationId),
            ["message_ref"] = Cut((inbound.Channel ?? "teams") + ":" + (inbound.ActivityId ?? "unknown"), 500),
            ["excerpt"] = text.Length == 0 ? null : PyText.Prefix(text, ExcerptChars),
            ["received_at"] = now.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
        };
        return (JsonArray)PyNode.Copy(store.Reply(reply)["matched"])!;
    }

    /// <summary>
    /// The conversation a reply is matched on, in the form a request records (the chat or channel ID Work IQ shows): a
    /// Teams channel activity's <c>;messageid=</c> suffix is dropped. A one-to-one chat's activity conversation ID is not
    /// a Graph chat ID at all, which is why the procedure records each person's directory ID: the ID decides first.
    /// </summary>
    internal static string? Conversation(string? conversationId)
    {
        if (string.IsNullOrEmpty(conversationId))
        {
            return null;
        }

        var cut = conversationId.IndexOf(";messageid=", StringComparison.OrdinalIgnoreCase);
        return Cut(cut > 0 ? conversationId[..cut] : conversationId, 500);
    }

    /// <summary>The replies past their follow-up time that the manager was not yet told about (<c>request_state.py due</c>).</summary>
    public static List<JsonObject> Due(string account, string stateRoot, DateTimeOffset now)
    {
        try
        {
            using var store = new RequestStore(account, stateRoot, readOnly: true);
            var at = now.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
            return [.. ((JsonArray)store.Due(at)["due"]!).Select(item => PyNode.CopyObject(item)).Take(MaxFollowUpsPerPass)];
        }
        catch (NotInitialized)
        {
            return [];
        }
    }

    /// <summary>
    /// Records that the manager was told about one missing reply (<c>request_state.py remind</c>); with
    /// <paramref name="nextAt"/>, it falls due again then.
    /// </summary>
    public static void Remind(string account, string stateRoot, string requestId, string taskKey, string? nextAt = null)
    {
        using var store = new RequestStore(account, stateRoot);
        store.Remind(requestId, taskKey, nextAt);
    }

    /// <summary>
    /// The one note a follow-up pass sends the manager: who has not answered, about what, since when, and what they can
    /// say next. Fixed text over Margo's own records; the names in it are what the requests recorded.
    /// </summary>
    public static string FollowUpNote(IReadOnlyList<JsonObject> due)
    {
        ArgumentNullException.ThrowIfNull(due);
        var builder = new StringBuilder(due.Count == 1 ? "A reply is overdue for one of your requests:\n" : "Replies are overdue for your requests:\n");
        foreach (var item in due)
        {
            var asked = PyNode.AsString(item["asked_at"]) is { Length: >= 10 } at ? " (asked " + at[..10] + ")" : "";
            builder.Append("- ").Append(DataBlock.Label(PyNode.AsString(item["counterpart"]?["name"]), "Someone", 80))
                   .Append(" hasn't answered about \"").Append(DataBlock.Label(PyNode.AsString(item["task_title"]), "their part", 120))
                   .Append("\" for \"").Append(DataBlock.Label(PyNode.AsString(item["request_title"]), "a request", 120)).Append('"')
                   .Append(asked).Append('\n');
        }

        return builder.Append("Want me to nudge them, give it a new date, or take it another way? Tell me here.").ToString();
    }

    /// <summary>What a run is told about the open requests, before the message it handles.</summary>
    public static string ContextBlock(string digest) =>
        "[Your records of your manager's open requests (request_state.py digest), for context only:\n" + digest + "]\n\n";

    /// <summary>What a run started by a reply is told about the sub-tasks the reply answers.</summary>
    public static string Matches(JsonArray matched)
    {
        ArgumentNullException.ThrowIfNull(matched);
        var builder = new StringBuilder();
        foreach (var match in matched)
        {
            builder.Append("- request ").Append(PyNode.AsString(match?["request_id"])).Append(" \"")
                   .Append(DataBlock.Label(PyNode.AsString(match?["request_title"]), "?", 200)).Append("\", sub-task ")
                   .Append(PyNode.AsString(match?["task_key"])).Append(" \"")
                   .Append(DataBlock.Label(PyNode.AsString(match?["task_title"]), "?", 200)).Append("\" (waiting on ")
                   .Append(DataBlock.Label(PyNode.AsString(match?["counterpart"]?["name"]), "?", 80)).Append(")\n");
        }

        return builder.ToString();
    }

    private static string Cut(string value, int max) => PyRepr.Length(value) > max ? PyText.Prefix(value, max) : value;
}

using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Margo.Cloud.Core;
using Margo.Cloud.Guard;
using Margo.Cloud.State.Core;

namespace Margo.Cloud.Orchestrator;

/// <summary>What one listening pass found and did (counts only).</summary>
/// <param name="Status"><c>listened</c>, <c>quiet</c> (nothing new), <c>partial</c> (what was read was observed, but
/// some rooms could not be read up to now: a read went unanswered, a room had more new messages than a pass reads, or
/// a limit on rooms, teams or channels was reached; those rooms are read again from where they stopped),
/// <c>skipped</c> (off, over the daily limit, or no manager) or <c>failed</c> (no token, no room list answered, or the
/// run failed before any note). Only <c>listened</c> and <c>quiet</c> mean every room was covered (<see cref="Covered"/>).</param>
/// <param name="Rooms">Rooms with new messages.</param>
/// <param name="Messages">New messages read.</param>
/// <param name="Notes">Notes to the manager attempted.</param>
/// <param name="Behind">Rooms left to be read again from their own checkpoint.</param>
public sealed record RoomPass(string Status, int Rooms = 0, int Messages = 0, int Notes = 0, int Behind = 0)
{
    /// <summary>True when everything said in every room Margo is in was read up to the start of the pass and, if
    /// anything was, observed.</summary>
    public bool Covered => Status is "listened" or "quiet";
}

/// <summary>
/// Where one room has been read to. Every message at or before <see cref="From"/> is done. When <see cref="GapEnd"/> is
/// set, a pass stopped before reaching <see cref="From"/>: the messages from <see cref="GapEnd"/> to <see cref="ReadTo"/>
/// were read, the ones between <see cref="From"/> and <see cref="GapEnd"/> were not yet, and anything after
/// <see cref="ReadTo"/> is new.
/// </summary>
public sealed record RoomMark(DateTimeOffset From, DateTimeOffset? GapEnd = null, DateTimeOffset? ReadTo = null)
{
    /// <summary>Whether a message written at <paramref name="at"/> is still to be read.</summary>
    public bool Unread(DateTimeOffset at) =>
        at > From && (GapEnd is not { } gap || ReadTo is not { } to || at < gap || at > to);
}

/// <summary>
/// Where listening has read each room up to, kept by the listener between passes. A room it has not met yet is read
/// from <see cref="Floor"/>, which moves only after a pass that saw every room Margo is in; each room it has met keeps
/// its own <see cref="RoomMark"/>, so a room that could not be read in one pass is read from where it stopped, and a
/// room that was read is not read again. Held in memory: it starts again with the container.
/// </summary>
public sealed class RoomCheckpoints(DateTimeOffset floor)
{
    private readonly Dictionary<string, RoomMark> _rooms = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _teamsListed = new(StringComparer.Ordinal);

    /// <summary>Past this many teams, those listed longest ago are forgotten (and so listed first again).</summary>
    public const int MaxTeamsRemembered = 256;

    /// <summary>Where a room not met yet is read from.</summary>
    public DateTimeOffset Floor { get; private set; } = floor;

    /// <summary>Rooms that are behind the floor or have a gap left to read.</summary>
    public int Behind => _rooms.Values.Count(mark => mark.From < Floor || mark.GapEnd is not null);

    /// <summary>The oldest point any room is read from.</summary>
    public DateTimeOffset Oldest => _rooms.Count == 0 ? Floor : new[] { Floor, _rooms.Values.Min(mark => mark.From) }.Min();

    /// <summary>When a team's channels were last listed; never is the earliest.</summary>
    public DateTimeOffset TeamListed(string teamId) => _teamsListed.TryGetValue(teamId, out var at) ? at : DateTimeOffset.MinValue;

    /// <summary>Where <paramref name="id"/> has been read to.</summary>
    public RoomMark Mark(string id) => _rooms.TryGetValue(id, out var mark) ? mark : new RoomMark(Floor);

    /// <summary>Gives up on what was said before <paramref name="oldest"/>; true when a room or the floor was behind it,
    /// so something said then is never read.</summary>
    public bool Clamp(DateTimeOffset oldest)
    {
        var dropped = Floor < oldest;
        if (dropped)
        {
            Floor = oldest;
        }

        foreach (var (id, mark) in _rooms.ToList())
        {
            if (mark.From >= oldest)
            {
                continue;
            }

            dropped = true;
            _rooms[id] = mark.GapEnd is { } gap && gap > oldest ? mark with { From = oldest } : new RoomMark(oldest);
        }

        return dropped;
    }

    /// <summary>Records what a pass read. After a pass that saw every room, rooms read up to its start need no entry of
    /// their own and rooms no longer listed are forgotten.</summary>
    internal void Commit(RoomCoverage coverage)
    {
        foreach (var (id, mark) in coverage.Marks)
        {
            _rooms[id] = mark;
        }

        foreach (var team in coverage.TeamsListed ?? [])
        {
            _teamsListed[team] = coverage.Started;
        }

        if (_teamsListed.Count > MaxTeamsRemembered)
        {
            foreach (var (team, _) in _teamsListed.OrderBy(pair => pair.Value).Take(_teamsListed.Count - MaxTeamsRemembered).ToList())
            {
                _teamsListed.Remove(team);
            }
        }

        if (!coverage.SawEveryRoom)
        {
            return;
        }

        Floor = coverage.Started;
        foreach (var id in _rooms.Keys.ToList())
        {
            if (!coverage.Marks.TryGetValue(id, out var mark) || mark == new RoomMark(coverage.Started))
            {
                _rooms.Remove(id);
            }
        }
    }
}

/// <summary>What one read of the rooms covered: the new mark of every room it listed, and whether it listed them all.</summary>
internal sealed record RoomCoverage(DateTimeOffset Started, Dictionary<string, RoomMark> Marks, bool SawEveryRoom,
                                    IReadOnlyList<string>? TeamsListed = null)
{
    /// <summary>Rooms it listed but could not read up to <see cref="Started"/>.</summary>
    public int Behind => Marks.Values.Count(mark => mark != new RoomMark(Started));
}

/// <summary>One message someone wrote in a room Margo is in, as plain text.</summary>
internal sealed record RoomMessage(DateTimeOffset At, string Sender, string Text);

/// <summary>A room with new messages: a group chat, a meeting chat or a channel.</summary>
internal sealed record Room(string Kind, string Name, string Id, List<RoomMessage> Messages);

/// <summary>
/// Reads the rooms Margo is a member of (group and meeting chats, channels of teams she is in) through Work IQ with her
/// own token, each from its own checkpoint. Bounded: <see cref="MaxRooms"/> rooms with new messages,
/// <see cref="MaxPagesPerRoom"/> pages of a room and <see cref="MaxExtraPages"/> such further pages in all,
/// <see cref="MaxTeams"/> teams and <see cref="MaxChannels"/> channels, at most <see cref="MaxChars"/> characters.
/// Whatever a bound leaves out is reported in <see cref="Coverage"/>, never passed off as read: the rooms that waited
/// longest are read first next time. One-to-one chats are not rooms: messages to Margo there arrive on their own.
/// </summary>
internal sealed partial class RoomReader(WorkIQGuard guard, string agentUserId)
{
    /// <summary>At most this many rooms with new messages are read in one pass.</summary>
    public const int MaxRooms = 8;

    /// <summary>At most this many characters of one message.</summary>
    public const int MaxMessageChars = 600;

    /// <summary>At most this many characters in all.</summary>
    public const int MaxChars = 15_000;

    /// <summary>At most this many teams and channels are looked at.</summary>
    public const int MaxTeams = 3;

    public const int MaxChannels = 6;

    /// <summary>The chats listed in one pass.</summary>
    public const int ChatPage = 20;

    /// <summary>Messages asked for in one page of a room.</summary>
    public const int MessagePage = 10;

    /// <summary>At most this many pages of one room in one pass.</summary>
    public const int MaxPagesPerRoom = 3;

    /// <summary>At most this many pages beyond each room's first, across all rooms in one pass.</summary>
    public const int MaxExtraPages = 8;

    private int _extraPages;

    /// <summary>Whether the last unanswered read was refused as closed to her (403) or gone (404).</summary>
    private bool _closed;

    /// <summary>
    /// True when a read in this pass went unanswered (an error, a timeout, a spent budget). A room that is closed to
    /// her (403) or gone (404) is not counted: reading again would not open it.
    /// </summary>
    public bool Incomplete { get; private set; }

    /// <summary>True when at least one list of rooms (chats, or teams) was answered.</summary>
    public bool Listed { get; private set; }

    /// <summary>What the last <see cref="ReadAsync"/> covered.</summary>
    public RoomCoverage? Coverage { get; private set; }

    public async Task<List<Room>> ReadAsync(RoomCheckpoints checkpoints, DateTimeOffset started, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(checkpoints);
        var rooms = new List<Room>();
        var marks = new Dictionary<string, RoomMark>(StringComparer.Ordinal);
        var teamsListed = new List<string>();
        var sawEveryRoom = true;
        var done = new RoomMark(started);

        var chats = await FetchAsync("/me/chats?$expand=lastMessagePreview&$orderby=lastMessagePreview/createdDateTime desc&$top=" + ChatPage,
                                     cancellationToken).ConfigureAwait(false);
        if (chats is null)
        {
            sawEveryRoom = false;
        }
        else
        {
            Listed = true;
            var listed = (chats["value"] as JsonArray ?? []).OfType<JsonObject>().ToList();
            // Chats past this page were last written to before the last one on it: they hold nothing new for any room
            // unless that is still after the oldest checkpoint.
            if (chats["@odata.nextLink"] is not null
                && (listed.Count == 0 || Time(listed[^1]["lastMessagePreview"]?["createdDateTime"]) is not { } oldestListed || oldestListed > checkpoints.Oldest))
            {
                sawEveryRoom = false;
            }

            var waiting = new List<(JsonObject Chat, string Id, string Type, RoomMark Mark)>();
            foreach (var chat in listed)
            {
                var type = PyNode.AsString(chat["chatType"]);
                if (type is not ("group" or "meeting") || PyNode.AsString(chat["id"]) is not { Length: > 0 } id)
                {
                    continue;
                }

                var mark = checkpoints.Mark(id);
                var last = Time(chat["lastMessagePreview"]?["createdDateTime"]);
                if (last is null || last <= mark.From)
                {
                    marks[id] = done; // nothing written since it was last read
                    continue;
                }

                waiting.Add((chat, id, type, mark));
            }

            // The rooms that waited longest first, so a busy pass does not starve the same ones every time.
            foreach (var (chat, id, type, mark) in waiting.OrderBy(item => item.Mark.From))
            {
                if (rooms.Count >= MaxRooms)
                {
                    marks[id] = mark;
                    continue;
                }

                var (messages, next) = await ReadRoomAsync("/chats/" + id + "/messages?$top=" + MessagePage + "&$orderby=createdDateTime desc",
                                                           mark, started, ordered: true, cancellationToken).ConfigureAwait(false);
                marks[id] = next;
                if (messages.Count > 0)
                {
                    var name = PyNode.AsString(chat["topic"]) is { Length: > 0 } topic ? topic : type == "meeting" ? "a meeting chat" : "a group chat";
                    rooms.Add(new Room(type == "meeting" ? "meeting chat" : "group chat", name, id, messages));
                }
            }
        }

        var teams = await FetchAsync("/me/joinedTeams?$select=id,displayName", cancellationToken).ConfigureAwait(false);
        if (teams is null)
        {
            sawEveryRoom = false;
        }
        else
        {
            Listed = true;
            var joined = (teams["value"] as JsonArray ?? []).OfType<JsonObject>()
                .Select(team => (Team: team, Id: PyNode.AsString(team["id"])))
                .Where(team => team.Id is { Length: > 0 })
                .ToList();
            if (joined.Count > MaxTeams || teams["@odata.nextLink"] is not null)
            {
                sawEveryRoom = false;
            }

            // The teams whose channels were listed least recently (never, first), so more teams than a pass lists are
            // taken in turn.
            var channelsToRead = new List<(string Key, string TeamName, string ChannelName, string TeamId, string ChannelId, RoomMark Mark)>();
            foreach (var (team, teamId) in joined.OrderBy(team => checkpoints.TeamListed(team.Id!)).Take(MaxTeams))
            {
                var list = await FetchAsync("/teams/" + teamId + "/channels?$select=id,displayName", cancellationToken).ConfigureAwait(false);
                if (list is null || list["@odata.nextLink"] is not null)
                {
                    sawEveryRoom = false;
                }

                if (list is not null)
                {
                    teamsListed.Add(teamId!);
                }

                foreach (var channel in (list?["value"] as JsonArray ?? []).OfType<JsonObject>())
                {
                    if (PyNode.AsString(channel["id"]) is { Length: > 0 } channelId)
                    {
                        var key = teamId + "/" + channelId;
                        channelsToRead.Add((key, PyNode.AsString(team["displayName"]) ?? "a team", PyNode.AsString(channel["displayName"]) ?? "a channel",
                                            teamId!, channelId, checkpoints.Mark(key)));
                    }
                }
            }

            var read = 0;
            foreach (var channel in channelsToRead.OrderBy(item => item.Mark.From))
            {
                if (rooms.Count >= MaxRooms || read >= MaxChannels)
                {
                    marks[channel.Key] = channel.Mark;
                    continue;
                }

                read++;
                var (messages, next) = await ReadRoomAsync("/teams/" + channel.TeamId + "/channels/" + channel.ChannelId + "/messages?$top=" + MessagePage,
                                                           channel.Mark, started, ordered: false, cancellationToken).ConfigureAwait(false);
                marks[channel.Key] = next;
                if (messages.Count > 0)
                {
                    rooms.Add(new Room("channel", channel.TeamName + " / " + channel.ChannelName, channel.Key, messages));
                }
            }
        }

        Coverage = new RoomCoverage(started, marks, sawEveryRoom, teamsListed);
        return rooms;
    }

    /// <summary>
    /// One room's unread messages and its next mark. Pages are followed until they reach what was already read, within
    /// <see cref="MaxPagesPerRoom"/> and <see cref="MaxExtraPages"/>. A chat lists newest first, so a chat whose pages
    /// run out first keeps a gap below the oldest message read, and the next pass reads the new messages and then that
    /// gap directly (<c>createdDateTime lt</c>). A channel's order is not guaranteed and it cannot be filtered by time:
    /// one that runs out is read again from its checkpoint, so some of its messages may be shown twice, never lost.
    /// </summary>
    private async Task<(List<RoomMessage> Messages, RoomMark Next)> ReadRoomAsync(string path, RoomMark mark, DateTimeOffset started, bool ordered,
                                                                                CancellationToken cancellationToken)
    {
        var found = new List<RoomMessage>();
        var pages = 0;
        if (ordered && mark.GapEnd is { } gapEnd && mark.ReadTo is { } readTo)
        {
            var (fresh, freshDone, _) = await SegmentAsync(path, readTo, mark, started, found, () => pages++, cancellationToken).ConfigureAwait(false);
            if (fresh is null || !freshDone)
            {
                // Unanswered, or more new messages than a pass reads on top of an old gap: keep the old mark. The new
                // messages read here may be shown again next time.
                return (found, fresh is null && _closed ? new RoomMark(started) : mark);
            }

            var gapPath = path + "&$filter=createdDateTime lt " + gapEnd.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
            var (gap, gapDone, oldest) = await SegmentAsync(gapPath, mark.From, mark, started, found, () => pages++, cancellationToken).ConfigureAwait(false);
            if (gap is null)
            {
                // The new messages were read; the gap is still to read.
                return (found, _closed ? new RoomMark(started) : mark with { ReadTo = started });
            }

            return (found, gapDone ? new RoomMark(started) : new RoomMark(mark.From, oldest is { } below && below < gapEnd ? below : gapEnd, started));
        }

        var (data, done, oldestSeen) = await SegmentAsync(path, mark.From, mark, started, found, () => pages++, cancellationToken).ConfigureAwait(false);
        if (data is null)
        {
            // Closed to her or gone: reading again would not open it. Unanswered: read again from where it stood.
            return (found, _closed ? new RoomMark(started) : mark);
        }

        if (done)
        {
            return (found, new RoomMark(started));
        }

        // Read: everything from the oldest message on these pages to the start of the pass.
        return (found, ordered && oldestSeen is { } oldestRead ? new RoomMark(mark.From, oldestRead, started) : mark);
    }

    /// <summary>
    /// Pages of one room from <paramref name="path"/> down to <paramref name="stopAt"/>: adds the unread messages to
    /// <paramref name="found"/>. Returns the last page (null when a read went unanswered before any page), whether it
    /// reached <paramref name="stopAt"/> or the end, and the oldest message time seen.
    /// </summary>
    private async Task<(JsonObject? Last, bool Done, DateTimeOffset? Oldest)> SegmentAsync(
        string path, DateTimeOffset stopAt, RoomMark mark, DateTimeOffset started, List<RoomMessage> found, Func<int> countPage,
        CancellationToken cancellationToken)
    {
        DateTimeOffset? oldestSeen = null;
        JsonObject? last = null;
        while (true)
        {
            var page = countPage();
            if (page > 0 && (page >= MaxPagesPerRoom || _extraPages >= MaxExtraPages))
            {
                Incomplete = true;
                return (last, false, oldestSeen);
            }

            if (page > 0)
            {
                _extraPages++;
            }

            var data = await FetchAsync(path, cancellationToken).ConfigureAwait(false);
            if (data is null)
            {
                // Before any page: nothing read. After some: the pages read so far stand, like a spent budget.
                return (last, false, oldestSeen);
            }

            last = data;
            var reached = false;
            foreach (var message in (data["value"] as JsonArray ?? []).OfType<JsonObject>())
            {
                if (Time(message["createdDateTime"]) is not { } at)
                {
                    continue;
                }

                oldestSeen = oldestSeen is { } seen && seen < at ? seen : at;
                reached |= at <= stopAt;
                // A message written after the pass started is left for the next one, which reads from there.
                if (at <= started && mark.Unread(at) && Message(message) is { } read)
                {
                    found.Add(read with { At = at });
                }
            }

            if (reached || GuardPolicy.RelativeGraphLink(data["@odata.nextLink"]) is not { } next)
            {
                return (data, true, oldestSeen);
            }

            path = next;
        }
    }

    /// <summary>The rooms as the text an observation run is given: each room, then its new messages, oldest first.</summary>
    public static string Digest(IReadOnlyList<Room> rooms)
    {
        var text = new StringBuilder();
        foreach (var room in rooms)
        {
            var header = "## " + DataBlock.Label(room.Name, "a room") + " (" + room.Kind + ", " + room.Id + ")\n";
            if (text.Length + header.Length > MaxChars)
            {
                break;
            }

            text.Append(header);
            foreach (var message in room.Messages.OrderBy(message => message.At))
            {
                var line = "- " + message.At.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + " UTC, " + message.Sender + ": " + message.Text + "\n";
                if (text.Length + line.Length > MaxChars)
                {
                    text.Append("- [more messages not shown]\n");
                    break;
                }

                text.Append(line);
            }

            text.Append('\n');
        }

        return text.ToString();
    }

    private async Task<JsonObject?> FetchAsync(string path, CancellationToken cancellationToken)
    {
        _closed = false;
        var result = await guard.CallAsync("fetch", new JsonObject { ["on_data_of"] = Subjects.Self, ["entityUrls"] = new JsonArray(path) },
                                           RunModes.Unattended, cancellationToken).ConfigureAwait(false);
        if (result.Status != GuardStatuses.Ok)
        {
            var codes = GuardPolicy.StatusCodes(result.Data);
            _closed = result.Status == GuardStatuses.Error && codes.Count > 0 && codes.All(code => PyJson.AsInt(code) == 403 || PyJson.AsInt(code) == 404);
            Incomplete |= !_closed;
            return null;
        }

        return (TurnDocuments.FirstData(result.Data) ?? result.Data) as JsonObject;
    }

    /// <summary>A message someone else wrote, as plain text; null for her own, system and deleted messages and empty ones.</summary>
    private RoomMessage? Message(JsonObject message)
    {
        var sender = message["from"]?["user"];
        if (PyNode.AsString(message["messageType"]) is { } kind && kind != "message"
            || PyNode.AsString(sender?["id"]) == agentUserId || message["deletedDateTime"] is JsonValue)
        {
            return null;
        }

        var text = Plain(PyNode.AsString(message["body"]?["content"]) ?? "");
        if (text.Length == 0)
        {
            return null;
        }

        return new RoomMessage(default, DataBlock.Label(PyNode.AsString(sender?["displayName"]), "someone", 80),
                               text.Length > MaxMessageChars ? text[..MaxMessageChars] + " [cut]" : text);
    }

    private static DateTimeOffset? Time(JsonNode? value) =>
        PyNode.AsString(value) is { } text && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture,
                                                                       DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var at)
            ? at
            : null;

    /// <summary>A Teams message body (HTML) as one line of plain text.</summary>
    private static string Plain(string html)
    {
        var text = Tags().Replace(html, " ");
        return Spaces().Replace(WebUtility.HtmlDecode(text), " ").Trim();
    }

    [GeneratedRegex("<[^>]*>", RegexOptions.None, 1000)]
    private static partial Regex Tags();

    [GeneratedRegex(@"\s+", RegexOptions.None, 1000)]
    private static partial Regex Spaces();
}

using System.Text.Json.Nodes;
using Margo.Cloud.State.Core;
using Xunit;

namespace Margo.Cloud.Orchestrator.Tests;

/// <summary>
/// Requests with sub-tasks: the manager asks in their 1:1 chat or by email, Margo records a plan, a reply from someone
/// she waits on carries the work on, and a missing reply reaches the manager (and only the manager) once.
/// </summary>
public sealed class RequestTests
{
    private const string ChatId = "19:margo-dana-one-on-one";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static (Orchestrator Orchestrator, DirectoryTransport Transport, FakeModel Model) Create(TempState state, OrchestratorOptions? options,
                                                                                               params object?[] script)
    {
        var transport = new DirectoryTransport
        {
            Answer = (tool, arguments) => tool == "fetch" && PyNode.AsString(arguments["entityUrls"]?[0])!.StartsWith("/me/chats?", StringComparison.Ordinal)
                ? Task.FromResult(Fixtures.Obj("""
                    {"results": [{"statusCode": 200, "data": {"value": [
                      {"id": "19:margo-dana-one-on-one", "chatType": "oneOnOne", "members": [{"userId": "margo-user-1"}, {"userId": "principal-1"}]}]}}]}
                    """))
                : tool is "create_entity" or "do_action" ? Task.FromResult(Fixtures.Obj("""{"statusCode": 201}""")) : null,
        };
        var model = new FakeModel(script);
        var engine = new Margo.Cloud.Engine.Engine(model, "fictional-model", Fixtures.Root);
        var stores = new Dictionary<string, InMemoryLeaseStore>(StringComparer.Ordinal);
        var orchestrator = new Orchestrator(engine, transport, state.Path, container =>
        {
            lock (stores)
            {
                return stores.TryGetValue(container, out var store) ? store : stores[container] = new InMemoryLeaseStore();
            }
        }, (options ?? new OrchestratorOptions()) with
        {
            IntakeRetryDelays = [], StateCliCommand = StateCli.Command, Instance = new AgentInstance("agent-identity-1", "margo-user-1"),
        });
        return (orchestrator, transport, model);
    }

    private static Task<TurnReply> Handle(Orchestrator orchestrator, InboundEvent inbound) =>
        orchestrator.HandleAsync(inbound, kind => Task.FromResult<string?>(kind + "-token"), Cancel);

    private static Task<string?> Token(string kind) => Task.FromResult<string?>(kind + "-token");

    private static InboundEvent Manager(string text, string activity) => new()
    {
        AgentIdentityId = "agent-identity-1", AgentUserId = "margo-user-1", SenderId = "principal-1", SenderName = "Dana",
        ConversationId = "conv-manager", ConversationType = "personal", ActivityId = activity, Channel = "teams", Text = text,
    };

    private static InboundEvent Rafa(string text = "Friday works for the launch.") => new()
    {
        AgentIdentityId = "agent-identity-1", AgentUserId = "margo-user-1", SenderId = "colleague-1", SenderName = "Rafa",
        ConversationId = "19:margo-rafa-one-on-one", ConversationType = "personal", ActivityId = "r-1", Channel = "teams", Text = text,
    };

    /// <summary>A model call that records the launch-date request, waiting on Rafa (by directory ID) since a past date.</summary>
    private static JsonObject Plan() => FakeModel.Response("r1", FakeModel.Call("margo-state", PyJson.Dumps(new JsonObject
    {
        ["script"] = "request_state.py",
        ["args"] = new JsonArray("create", "teams:m-1", "--input", "-"),
        ["input"] = PyJson.Loads("""
            {"title": "Launch date", "goal": "Find out whether the launch can move to Friday.",
             "origin": {"channel": "teams", "ref": "teams:m-1"},
             "tasks": [
               {"key": "ask-rafa", "title": "Ask Rafa about Friday", "kind": "message", "counterpart": {"name": "Rafa", "id": "colleague-1"}},
               {"key": "rafa-reply", "title": "Rafa's answer", "kind": "await_reply", "depends_on": ["ask-rafa"],
                "counterpart": {"name": "Rafa", "id": "colleague-1"}, "follow_up_at": "2026-01-02T09:00:00Z"},
               {"key": "report", "title": "Tell Dana", "kind": "report", "depends_on": ["rafa-reply"]}]}
            """),
    })));

    private static IEnumerable<(string Tool, JsonObject Arguments, string Bearer)> Writes(DirectoryTransport transport) =>
        transport.Calls.Where(call => call.Tool is "create_entity" or "do_action");

    [Fact]
    public async Task A_reply_from_someone_she_waits_on_carries_the_request_on_and_the_manager_sees_it_in_chat()
    {
        using var state = new TempState();
        var (orchestrator, transport, model) = Create(state, null,
            Plan(), FakeModel.Final("I've recorded the plan."),
            FakeModel.Response("r2", FakeModel.Call("tell_manager", """{"via": "teams", "text": "Rafa says Friday works."}""")),
            FakeModel.Final("Told Dana."),
            FakeModel.Final("Rafa said Friday works."));

        // No request yet: the manager's chat carries no records block.
        await Handle(orchestrator, Manager("Find out from Rafa whether the launch can move to Friday.", "m-1"));
        Assert.DoesNotContain("open requests", model.Requests[0].ToJsonString(), StringComparison.Ordinal);
        Assert.Contains("req_", model.Requests[1].ToJsonString(), StringComparison.Ordinal);

        // Rafa answers: the reply is recorded against the sub-task and a continuation run (not an observation) follows.
        var reply = await Handle(orchestrator, Rafa());
        Assert.Equal(TurnStatuses.Queued, reply.Status);
        Assert.Null(reply.Reply); // never an answer to Rafa
        var continuation = model.Requests[2].ToJsonString();
        Assert.Contains("Someone you were waiting on for Dana", continuation, StringComparison.Ordinal);
        Assert.Contains("rafa-reply", continuation, StringComparison.Ordinal);
        Assert.DoesNotContain("An observation, not a request from your manager", continuation, StringComparison.Ordinal);
        var (tool, arguments, bearer) = Assert.Single(Writes(transport));
        Assert.Equal(("create_entity", "/chats/" + ChatId + "/messages", "margo-token"), (tool, PyNode.AsString(arguments["parentUrl"]), bearer));

        // Later in chat, the manager's turn starts from the records.
        await Handle(orchestrator, Manager("Where are we on the launch?", "m-2"));
        var chat = model.Requests[4].ToJsonString();
        Assert.Contains("open requests (request_state.py digest)", chat, StringComparison.Ordinal);
        Assert.Contains("Launch date", chat, StringComparison.Ordinal);
        Assert.Contains("1 of 3 sub-tasks done", chat, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_managers_email_starts_a_request_run_with_the_state_tool()
    {
        using var state = new TempState();
        var (orchestrator, transport, model) = Create(state, null,
            FakeModel.Response("r1", FakeModel.Call("tell_manager", """{"via": "email", "text": "Here's the plan.", "subject": "Re: launch"}""")),
            FakeModel.Final("Emailed Dana."));
        await Handle(orchestrator, new InboundEvent
        {
            AgentIdentityId = "agent-identity-1", AgentUserId = "margo-user-1", SenderId = "principal-1", SenderName = "Dana",
            ConversationId = "mail-thread-1", ActivityId = "mail-1", Channel = "mail", Text = "Ask Rafa about the launch date and let me know.",
        });
        var run = model.Requests[0].ToJsonString();
        Assert.Contains("request_state.py create email:mail-1 --input -", run, StringComparison.Ordinal);
        Assert.Contains("No open requests.", run, StringComparison.Ordinal);
        Assert.Contains("\"margo-state\"", model.Requests[0]["tools"]!.ToJsonString(), StringComparison.Ordinal);
        Assert.DoesNotContain("workiq-do_action", model.Requests[0]["tools"]!.ToJsonString(), StringComparison.Ordinal);
        Assert.Equal("/me/sendMail", PyNode.AsString(Assert.Single(Writes(transport)).Arguments["actionUrl"]));
    }

    [Fact]
    public async Task A_missing_reply_reaches_the_manager_once()
    {
        using var state = new TempState();
        var (orchestrator, transport, _) = Create(state, null, Plan(), FakeModel.Final("I've recorded the plan."));
        Assert.Equal(0, await orchestrator.FollowUpAsync(Token, Cancel)); // nothing recorded yet
        await Handle(orchestrator, Manager("Find out from Rafa whether the launch can move to Friday.", "m-1"));

        Assert.Equal(1, await orchestrator.FollowUpAsync(Token, Cancel));
        var (tool, arguments, bearer) = Assert.Single(Writes(transport));
        Assert.Equal(("create_entity", "/chats/" + ChatId + "/messages", "margo-token"), (tool, PyNode.AsString(arguments["parentUrl"]), bearer));
        var content = PyNode.AsString(PyJson.Loads(PyNode.AsString(arguments["jsonBody"])!)!["body"]!["content"])!;
        Assert.Contains("Rafa", content, StringComparison.Ordinal);
        Assert.Contains("Launch date", content, StringComparison.Ordinal);

        // Reminded: the next pass sends nothing, and nobody but the manager was ever written to.
        Assert.Equal(0, await orchestrator.FollowUpAsync(Token, Cancel));
        Assert.Single(Writes(transport));
    }

    [Fact]
    public async Task Switched_off_the_follow_up_pass_does_nothing()
    {
        using var state = new TempState();
        var (orchestrator, transport, _) = Create(state, new OrchestratorOptions { Backchannel = false });
        Assert.Equal(0, await orchestrator.FollowUpAsync(Token, Cancel));
        Assert.Empty(transport.Calls);
    }
}

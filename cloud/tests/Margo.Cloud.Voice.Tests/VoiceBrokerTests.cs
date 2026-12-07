using System.Text.Json.Nodes;
using Margo.Cloud.State.Core;

namespace Margo.Cloud.Voice.Tests;

/// <summary>
/// The broker without Margo's Entra page or instance: a host with its own accounts decides who may talk, and the
/// broker bridges the call. Not in Python.
/// </summary>
public sealed class VoiceBrokerTests
{
    private const string Refusal = "Your sign-in can't be used to talk to Alex.";

    private static VoiceCall Call(List<string> dispatched) => new(
        "Fictional host instructions.",
        new JsonArray(new JsonObject { ["type"] = "function", ["name"] = "recall", ["parameters"] = new JsonObject { ["type"] = "object" } }),
        (name, _, _) =>
        {
            dispatched.Add(PyNode.AsString(name)!);
            return Task.FromResult<JsonNode?>(new JsonObject { ["status"] = "ok" });
        },
        (work, token) => work(token),
        (name, result) => name + ": " + PyJson.Dumps(result));

    private static (VoiceBroker Broker, FakeVoiceLive VoiceLive, List<string> Tokens) Broker(List<string> dispatched)
    {
        var voiceLive = new FakeVoiceLive();
        var tokens = new List<string>();
        var broker = new VoiceBroker("https://voice.example.com/", new VoiceSettings("fictional-realtime"), (token, _) =>
        {
            tokens.Add(token);
            return token == "account-token" ? Task.FromResult(Call(dispatched)) : throw new TokenRejectedException("not this account");
        }, new VoiceBrokerOptions { VoiceLive = voiceLive, SignInRefused = Refusal });
        return (broker, voiceLive, tokens);
    }

    /// <summary>Answers the broker's close, as a browser does.</summary>
    private static Task Closed(System.Net.WebSockets.WebSocket client) =>
        client.CloseOutputAsync(System.Net.WebSockets.WebSocketCloseStatus.NormalClosure, null, TestContext.Current.CancellationToken);

    [Fact]
    public async Task The_host_refuses_a_sign_in_and_nothing_reaches_Voice_Live()
    {
        var (broker, voiceLive, tokens) = Broker([]);
        var (server, client, _) = MessageSocketTests.Pair();
        using var page = new PageSocket(client);
        var run = broker.RunAsync(server, TestContext.Current.CancellationToken);
        await page.HelloAsync("someone-else");

        var error = await page.ReceiveJsonAsync();
        Assert.Equal($$"""{"type": "error", "fatal": true, "message": "{{Refusal}}"}""", PyJson.Dumps(error));
        Assert.Empty(await page.DrainAsync());
        await Closed(client);
        await run.WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);
        Assert.Equal(["someone-else"], tokens);
        Assert.Empty(voiceLive.Connects);
    }

    [Fact]
    public async Task An_accepted_caller_gets_the_host_s_instructions_and_tools_and_calls_reach_the_host_s_dispatcher()
    {
        var dispatched = new List<string>();
        var (broker, voiceLive, _) = Broker(dispatched);
        var (server, client, _) = MessageSocketTests.Pair();
        using var page = new PageSocket(client);
        var run = broker.RunAsync(server, TestContext.Current.CancellationToken);
        await page.HelloAsync("account-token");

        var connection = await voiceLive.NextConnectionAsync();
        var update = await connection.NextSentAsync();
        Assert.Equal("session.update", PyNode.AsString(update["type"]));
        Assert.Equal("Fictional host instructions.", PyNode.AsString(update["session"]!["instructions"]));
        Assert.Equal(["recall"], ((JsonArray)update["session"]!["tools"]!).Select(tool => PyNode.AsString(tool!["name"])));

        connection.Push(Fixtures.Obj("""{"type": "session.updated"}"""));
        Assert.Equal("ready", PyNode.AsString((await page.ReceiveJsonAsync())["type"]));
        connection.Push(Fixtures.Obj("""{"type": "response.function_call_arguments.done", "name": "recall", "call_id": "c1", "arguments": "{}"}"""));
        JsonNode sent;
        while (PyNode.AsString((sent = await connection.NextSentAsync())["type"]) != "conversation.item.create")
        {
        }

        Assert.Equal(["recall"], dispatched);
        // The host's clip is told which function the result came from, so it can mark its own tools' results.
        Assert.Equal("""recall: {"status": "ok"}""", PyNode.AsString(sent["item"]!["output"]));
        connection.Push(null);
        var messages = await page.DrainAsync();
        Assert.Contains("""{"type": "closed", "reason": "call ended"}""", messages);
        await Closed(client);
        await run.WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);
    }
}

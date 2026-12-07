using System.Net.WebSockets;
using System.Text.Json.Nodes;
using Margo.Cloud.State.Core;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Margo.Cloud.Voice;

/// <summary>
/// What a host hands the broker once it has accepted a caller's sign-in: the session's instructions and tools, the
/// dispatcher every tool call runs through, and the lock that serialises state changes. The host builds it from its
/// own identity, binding and guard; the broker never sees a token.
/// </summary>
/// <param name="Instructions">The voice session's instructions.</param>
/// <param name="Tools">The function tools offered to the voice model.</param>
/// <param name="Dispatch">Runs one tool call (name, raw arguments); normally the engine's dispatcher with the host's
/// guard, so voice passes the same guard, state tool and budgets as a chat turn.</param>
/// <param name="RunLocked">Runs a call that must hold the caller's state lease (<see cref="VoiceSession.LockedTools"/>).</param>
/// <param name="Clip">Turns one tool result (the function's name, its result) into the text the voice model is given,
/// bounded. Margo uses the engine's clip at <see cref="VoiceBroker.DefaultMaxOutputChars"/>; a host with registered tool
/// sources marks their results as observed data (<c>RegisteredTools.ModelOutput</c> in Margo.Cloud.Engine).</param>
public sealed record VoiceCall(
    string Instructions,
    JsonArray Tools,
    Func<JsonNode?, JsonNode?, CancellationToken, Task<JsonNode?>> Dispatch,
    Func<Func<CancellationToken, Task<JsonNode?>>, CancellationToken, Task<JsonNode?>> RunLocked,
    Func<string?, JsonNode?, string> Clip);

/// <summary>Settings of <see cref="VoiceBroker"/>; null members take Margo's defaults.</summary>
public sealed record VoiceBrokerOptions
{
    /// <summary>Opens Voice Live sessions; null for <see cref="VoiceLiveConnector"/>.</summary>
    public IVoiceLiveConnector? VoiceLive { get; init; }

    /// <summary>The logger; null logs nothing.</summary>
    public ILogger? Logger { get; init; }

    /// <summary>The clock (the session's time limit, the hello timeout); null for the system clock.</summary>
    public TimeProvider? Time { get; init; }

    /// <summary>Sent to the caller when the host refuses the sign-in.</summary>
    public string SignInRefused { get; init; } = VoiceBroker.DefaultSignInRefused;

    /// <summary>Sent to the caller when anything else fails.</summary>
    public string SessionFailed { get; init; } = VoiceBroker.DefaultSessionFailed;
}

/// <summary>
/// The voice broker, independent of who signs the caller in: one WebSocket from a caller (Margo's browser page, or a
/// native app such as Alex's) bridged to one Azure Voice Live session.
/// </summary>
/// <remarks>
/// <para>The protocol is Margo's voice page protocol: the caller's first text message is
/// <c>{"type": "hello", "token": "..."}</c>, within <see cref="HelloSeconds"/>; then <see cref="VoiceBridge"/>'s
/// events both ways until either side ends, the caller sends <c>stop</c>, or the settings' time limit passes; then
/// <c>{"type": "closed", "reason": ...}</c>. A failure sends <c>{"type": "error", "fatal": true, "message": ...}</c>.</para>
/// <para>Who may talk is the host's decision, made in the <c>open</c> callback with the hello token: Margo Cloud checks
/// an Entra sign-in against its instance's manager; another host checks its own account tokens. The callback throws
/// <see cref="TokenRejectedException"/> to refuse; its message is logged (it must not hold the token) and the caller
/// is told only <see cref="VoiceBrokerOptions.SignInRefused"/>.</para>
/// <para>No audio or transcript is stored, and tokens, audio and text are never logged.</para>
/// </remarks>
public sealed class VoiceBroker
{
    /// <summary><c>MAX_FRAME</c>: the largest message the caller may send.</summary>
    public const int MaxFrame = 256 * 1024;

    /// <summary><c>HELLO_SECONDS</c>: how long the first message may take.</summary>
    public static readonly TimeSpan HelloSeconds = TimeSpan.FromSeconds(15);

    /// <summary>A ping every 20 seconds, closed after 10 more without a pong.</summary>
    public static readonly TimeSpan Heartbeat = TimeSpan.FromSeconds(20);

    /// <summary>The most of one tool result that is given to the voice model by default.</summary>
    public const int DefaultMaxOutputChars = 8000;

    /// <summary>Margo's refusal text.</summary>
    public const string DefaultSignInRefused = "Your sign-in can't be used to talk to this Margo.";

    /// <summary>Margo's failure text.</summary>
    public const string DefaultSessionFailed = "Something failed on my side, so the call ended. Nothing was sent.";

    private readonly Func<string, CancellationToken, Task<VoiceCall>> _open;
    private readonly IVoiceLiveConnector _voiceLive;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private readonly string _signInRefused;
    private readonly string _sessionFailed;

    /// <param name="endpoint">The Voice Live endpoint.</param>
    /// <param name="settings">The voice settings.</param>
    /// <param name="open">Checks the hello token and builds the call; throws <see cref="TokenRejectedException"/> to
    /// refuse the caller.</param>
    /// <param name="options">Optional settings.</param>
    public VoiceBroker(string endpoint, VoiceSettings settings, Func<string, CancellationToken, Task<VoiceCall>> open,
                       VoiceBrokerOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(endpoint);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(open);
        options ??= new VoiceBrokerOptions();
        Endpoint = endpoint;
        Settings = settings;
        _open = open;
        _voiceLive = options.VoiceLive ?? new VoiceLiveConnector();
        _logger = options.Logger ?? NullLogger.Instance;
        _time = options.Time ?? TimeProvider.System;
        _signInRefused = options.SignInRefused;
        _sessionFailed = options.SessionFailed;
    }

    /// <summary>The Voice Live endpoint.</summary>
    public string Endpoint { get; }

    /// <summary>The voice settings.</summary>
    public VoiceSettings Settings { get; }

    /// <summary>Tests only: <see cref="HelloSeconds"/>.</summary>
    internal TimeSpan HelloTimeout { get; set; } = HelloSeconds;

    /// <summary>
    /// Runs one call on an accepted WebSocket until it ends, then closes the socket. Accept it with
    /// <see cref="Heartbeat"/> as the keep-alive interval and half of it as the timeout.
    /// </summary>
    public async Task RunAsync(WebSocket socket, CancellationToken aborted)
    {
        ArgumentNullException.ThrowIfNull(socket);
        var ws = new MessageSocket(socket, MaxFrame);
        await using (ws.ConfigureAwait(false))
        {
            await RunAsync(ws, aborted).ConfigureAwait(false);
        }
    }

    /// <summary><c>socket</c> after the handshake: the session, the fatal message if it fails, and the close.</summary>
    internal async Task RunAsync(MessageSocket ws, CancellationToken aborted)
    {
        try
        {
            await SessionAsync(ws, aborted).ConfigureAwait(false);
        }
        catch (TokenRejectedException exc)
        {
            if (_logger.IsEnabled(LogLevel.Information))
            {
                _logger.LogInformation("voice sign-in refused: {Reason}", exc.Message);
            }

            await FatalAsync(ws, _signInRefused).ConfigureAwait(false);
        }
        catch (Exception exc) when (!(exc is OperationCanceledException && aborted.IsCancellationRequested))
        {
            _logger.LogError(exc, "voice session failed");
            await FatalAsync(ws, _sessionFailed).ConfigureAwait(false);
        }
        finally
        {
            await ws.CloseAsync().ConfigureAwait(false);
        }
    }

    private static async Task FatalAsync(MessageSocket ws, string message)
    {
        if (ws.Closed)
        {
            return;
        }

        try
        {
            await SendJsonAsync(ws, new JsonObject { ["type"] = "error", ["fatal"] = true, ["message"] = message }, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception exc) when (exc is InvalidOperationException or WebSocketException or IOException)
        {
            // The caller went away while the message was being sent; the socket is closed next.
        }
    }

    /// <summary><c>ws.send_json(message)</c>: <c>json.dumps</c> text.</summary>
    private static Task SendJsonAsync(MessageSocket ws, JsonObject message, CancellationToken cancellationToken) =>
        ws.SendTextAsync(PyJson.Dumps(message), cancellationToken);

    private async Task SessionAsync(MessageSocket ws, CancellationToken cancellationToken)
    {
        var hello = await ws.ReceiveAsync(cancellationToken).WaitAsync(HelloTimeout, _time, cancellationToken).ConfigureAwait(false);
        var data = hello.Kind == SocketMessageKind.Text ? PyJson.Loads(hello.Text!) : new JsonObject();
        var token = data is JsonObject values && PyNode.Is(PyNode.Get(values, "type"), "hello") ? PyNode.Get(values, "token") : null;
        if (PyNode.AsString(token) is not { Length: > 0 } userToken)
        {
            throw new TokenRejectedException("no token");
        }

        var call = await _open(userToken, cancellationToken).ConfigureAwait(false);
        await ConverseAsync(ws, call, cancellationToken).ConfigureAwait(false);
    }

    /// <summary><c>_converse</c>: the Voice Live session, both directions, until either side ends, the person stops, or
    /// the time limit; then <c>closed</c> with the reason.</summary>
    private async Task ConverseAsync(MessageSocket ws, VoiceCall call, CancellationToken cancellationToken)
    {
        var connection = await _voiceLive.ConnectAsync(Endpoint, Settings.Model, cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var bridge = new VoiceBridge(call.Dispatch, connection.SendAsync, (message, token) => SendJsonAsync(ws, message, token), Settings,
                                         call.Clip, call.RunLocked,
                                         () => _time.GetTimestamp() / (double)_time.TimestampFrequency);
            await bridge.StartAsync(call.Instructions, call.Tools, cancellationToken).ConfigureAwait(false);

            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

            async Task FromService()
            {
                while (await connection.ReceiveAsync(stop.Token).ConfigureAwait(false) is { } serviceEvent)
                {
                    await bridge.FromServiceAsync(serviceEvent, stop.Token).ConfigureAwait(false);
                }
            }

            async Task FromClient()
            {
                while (true)
                {
                    var message = await ws.ReceiveAsync(stop.Token).ConfigureAwait(false);
                    if (message.Kind != SocketMessageKind.Text)
                    {
                        return;
                    }

                    JsonNode? payload;
                    try
                    {
                        payload = PyJson.Loads(message.Text!);
                    }
                    catch (PyValueError)
                    {
                        continue;
                    }

                    if (await bridge.FromClientAsync(payload, stop.Token).ConfigureAwait(false) == "stop")
                    {
                        return;
                    }
                }
            }

            var tasks = new[] { Task.Run(FromService, CancellationToken.None), Task.Run(FromClient, CancellationToken.None) };
            var limit = Task.Delay(Limit(Settings.MaxSeconds), _time, stop.Token);
            try
            {
                await Task.WhenAny(tasks[0], tasks[1], limit).ConfigureAwait(false);
            }
            finally
            {
                await stop.CancelAsync().ConfigureAwait(false);
                foreach (var task in tasks.Append(limit))
                {
                    // Python cancels both and never reads their outcome: an error in either ends the call quietly.
                    _ = task.ContinueWith(static finished => _ = finished.Exception, CancellationToken.None,
                                          TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                }
            }

            var reason = bridge.Expired() ? "time limit reached" : "call ended";
            if (!ws.Closed)
            {
                await SendJsonAsync(ws, new JsonObject { ["type"] = "closed", ["reason"] = reason }, CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    /// <summary><c>asyncio.wait(timeout=max_seconds)</c>: zero or less returns at once; the longest .NET timer is about
    /// 49 days.</summary>
    private static TimeSpan Limit(long seconds) =>
        seconds <= 0 ? TimeSpan.Zero : TimeSpan.FromMilliseconds(Math.Min(seconds * 1000.0, uint.MaxValue - 1.0));
}

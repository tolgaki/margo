using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Margo.Cloud.Core;
using Margo.Cloud.Engine;
using Margo.Cloud.Guard;
using Margo.Cloud.Orchestrator;
using Margo.Cloud.State.Core;
using Margo.Cloud.Voice.Jwt;
using Microsoft.Extensions.Logging;

namespace Margo.Cloud.Voice;

/// <summary>
/// The two tokens a voice session needs, which the Host acquires with the Microsoft 365 Agents SDK (Python:
/// <c>connections.get_default_connection()</c>).
/// </summary>
public interface IVoiceTokens
{
    /// <summary><c>connection.get_agentic_user_token(tenant_id, agent_identity_id, agent_user_id, scopes)</c>: Margo's
    /// own token for this instance. Null or empty means none ("no agent token").</summary>
    Task<string?> GetAgenticUserTokenAsync(string tenantId, string agentIdentityId, string agentUserId, IReadOnlyList<string> scopes,
                                           CancellationToken cancellationToken);

    /// <summary><c>connection.acquire_token_on_behalf_of(scopes, user_token)</c>: the manager's Work IQ token on behalf
    /// of their voice sign-in. Asked only when principal access is <c>obo</c>.</summary>
    Task<string?> AcquireTokenOnBehalfOfAsync(IReadOnlyList<string> scopes, string userToken, CancellationToken cancellationToken);
}

/// <summary>Optional settings of <see cref="VoiceService"/>; null members take the Python defaults.</summary>
public sealed record VoiceServiceOptions
{
    /// <summary>The blueprint's delegated voice scope (Python <c>scope="Voice.Talk"</c>; the Host passes
    /// <c>MARGO_VOICE_SCOPE</c>).</summary>
    public string Scope { get; init; } = "Voice.Talk";

    /// <summary>
    /// The app the voice page signs the person in with (<c>MARGO_VOICE_CLIENT_ID</c>). Agent blueprints cannot hold the
    /// page's redirect URI, so a separate single-page-app registration signs in and asks for the blueprint's voice
    /// scope. Null or empty signs in as the blueprint itself. The token check is the same either way: its audience is
    /// the blueprint and its scope the voice scope.
    /// </summary>
    public string? PageClientId { get; init; }

    /// <summary>The voice settings; null reads them from the environment (<see cref="VoiceSettings.FromEnv"/>).</summary>
    public VoiceSettings? Settings { get; init; }

    /// <summary>The Voice Live endpoint; null or empty reads <c>VOICE_LIVE_ENDPOINT</c>.</summary>
    public string? Endpoint { get; init; }

    /// <summary>Opens Voice Live sessions; null for <see cref="VoiceLiveConnector"/>.</summary>
    public IVoiceLiveConnector? VoiceLive { get; init; }

    /// <summary>Reads the tenant's signing keys; null for <see cref="HttpJwksSource"/>.</summary>
    public IJwksSource? Keys { get; init; }

    /// <summary>The <c>margo.voice</c> logger; null logs nothing.</summary>
    public ILogger? Logger { get; init; }

    /// <summary>The clock (key cache, claim checks, the session's time limit); null for the system clock.</summary>
    public TimeProvider? Time { get; init; }
}

/// <summary>
/// <c>VoiceService</c> (<c>voice/server.py</c>): the voice endpoint inside one instance container: the page, its
/// sign-in config and the session.
/// </summary>
/// <remarks>
/// Order, each step failing closed:
/// <list type="number">
/// <item>The page signs the person in with Entra (authorization code + PKCE) for the blueprint's delegated voice scope
/// and sends the token as its first WebSocket message.</item>
/// <item>The token's signature, issuer and expiry are verified against the tenant's published keys, then its tenant,
/// audience, scope and caller (<see cref="VoiceClaims.Check"/>).</item>
/// <item>Margo's own token is obtained for this instance, and her manager is looked up in the directory exactly as in a
/// Teams turn. Only the manager may talk to her.</item>
/// <item>The manager's token for Work IQ is obtained on behalf of the person's sign-in.</item>
/// <item>A Voice Live session starts with Margo's instructions and tools; every tool call runs through the engine's
/// dispatcher, the guard and, for state, the state lease.</item>
/// </list>
/// No audio or transcript is stored, and tokens, audio and text are never logged.
/// </remarks>
public sealed class VoiceService : IDisposable
{
    /// <summary><c>WORKIQ_SCOPE</c>.</summary>
    public const string WorkIQScope = WorkIQScopes.DefaultScope;

    /// <summary><c>VOICE_CALL_BUDGET</c>: Work IQ calls per voice session.</summary>
    public const int VoiceCallBudget = 120;

    /// <summary><c>VOICE_STATE_BUDGET</c>: <c>margo-state</c> calls per voice session.</summary>
    public const int VoiceStateBudget = 60;

    /// <summary><c>MAX_FRAME</c>: the largest message the page may send (aiohttp refuses one that reaches it).</summary>
    public const int MaxFrame = VoiceBroker.MaxFrame;

    /// <summary><c>HELLO_SECONDS</c>: how long the first message may take.</summary>
    public static readonly TimeSpan HelloSeconds = VoiceBroker.HelloSeconds;

    /// <summary>The most of one tool result that is given to the voice model: spoken answers need less than a chat
    /// turn's, and realtime input costs more.</summary>
    public const int VoiceMaxOutputChars = VoiceBroker.DefaultMaxOutputChars;

    /// <summary>The page socket's <c>heartbeat</c>: a ping every 20 seconds, closed after 10 more without a pong.</summary>
    public static readonly TimeSpan Heartbeat = VoiceBroker.Heartbeat;

    /// <summary>Sent to the page when the sign-in cannot be used.</summary>
    public const string SignInRefused = VoiceBroker.DefaultSignInRefused;

    /// <summary>Sent to the page when anything else fails.</summary>
    public const string SessionFailed = VoiceBroker.DefaultSessionFailed;

    /// <summary>
    /// Appended to a call's instructions, before the digest of the manager's open requests: requests are the same in a
    /// call as in chat and email, and a call sends nothing to anyone.
    /// </summary>
    public const string RequestsAddendum = """
        # Your manager's requests

        Your records of your manager's open requests are listed at the end (request_state.py digest). Answer
        "where are we with ..." from them, and `request_state.py show ID` for detail: what is done, who you
        are waiting on and since when, and what is next.
        When your manager asks for something that takes several steps or other people, say the plan back in
        one or two sentences, record it with `request_state.py create` (a key such as
        `voice:2026-11-20-q3-numbers`, origin channel `voice`), and do the lookups you can now. Nothing
        goes to anyone else from a call: draft messages, mark those sub-tasks blocked with "draft ready;
        waiting for your go-ahead in Teams", and tell your manager they can say go in your Teams chat.

        Open requests:
        """;

    private readonly Margo.Cloud.Orchestrator.Orchestrator _orchestrator;
    private readonly IVoiceTokens _tokens;
    private readonly VoiceBroker _broker;
    private readonly EntraTokenVerifier _verifier;
    private readonly HttpJwksSource? _ownedKeys;
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<string, bool> _initialised = new(StringComparer.Ordinal);

    /// <param name="orchestrator">The instance's orchestrator: its engine, Work IQ transport, state root, state sync,
    /// recorders, principal access mode and <c>margo-state</c> command.</param>
    /// <param name="tokens">Margo's agentic token and the on-behalf-of exchange.</param>
    /// <param name="instance">This container's instance.</param>
    /// <param name="tenantId">The tenant.</param>
    /// <param name="clientId">The blueprint's application ID.</param>
    /// <param name="options">Optional settings.</param>
    /// <exception cref="InvalidOperationException">No Voice Live endpoint ("VOICE_LIVE_ENDPOINT is required for voice"):
    /// fail at start-up, not mid-call.</exception>
    /// <exception cref="PyValueError">No settings were given and the environment's are missing or invalid.</exception>
    public VoiceService(Margo.Cloud.Orchestrator.Orchestrator orchestrator, IVoiceTokens tokens, AgentInstance instance, string tenantId,
                        string clientId, VoiceServiceOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(orchestrator);
        ArgumentNullException.ThrowIfNull(tokens);
        ArgumentNullException.ThrowIfNull(instance);
        ArgumentNullException.ThrowIfNull(tenantId);
        ArgumentNullException.ThrowIfNull(clientId);
        options ??= new VoiceServiceOptions();
        var endpoint = string.IsNullOrEmpty(options.Endpoint) ? PyRuntime.GetEnv("VOICE_LIVE_ENDPOINT") : options.Endpoint;
        if (string.IsNullOrEmpty(endpoint))
        {
            throw new InvalidOperationException("VOICE_LIVE_ENDPOINT is required for voice");
        }

        Endpoint = endpoint;
        _orchestrator = orchestrator;
        _tokens = tokens;
        Instance = instance;
        TenantId = tenantId;
        ClientId = clientId;
        PageClientId = string.IsNullOrEmpty(options.PageClientId) ? clientId : options.PageClientId;
        Scope = options.Scope ?? throw new ArgumentException("the voice scope is required", nameof(options));
        Settings = options.Settings ?? VoiceSettings.FromEnv();
        _time = options.Time ?? TimeProvider.System;
        _broker = new VoiceBroker(endpoint, Settings, OpenAsync, new VoiceBrokerOptions
        {
            VoiceLive = options.VoiceLive,
            Logger = options.Logger,
            Time = _time,
        });
        IJwksSource keys;
        if (options.Keys is { } given)
        {
            keys = given;
        }
        else
        {
            _ownedKeys = new HttpJwksSource();
            keys = _ownedKeys;
        }

        // The sign-in is checked against the page's own app when there is one, never the blueprint: a token for the
        // blueprint is what the platform presents at /api/messages, and a person must not be able to hold one.
        _verifier = new EntraTokenVerifier(tenantId, PageClientId, Scope, keys, _time);
    }

    /// <summary>The Voice Live endpoint.</summary>
    public string Endpoint { get; }

    /// <summary>The voice settings.</summary>
    public VoiceSettings Settings { get; }

    /// <summary>This container's instance.</summary>
    public AgentInstance Instance { get; }

    /// <summary>The tenant.</summary>
    public string TenantId { get; }

    /// <summary>The blueprint's application ID.</summary>
    public string ClientId { get; }

    /// <summary>The app the page signs in with: <see cref="VoiceServiceOptions.PageClientId"/>, or the blueprint.</summary>
    public string PageClientId { get; }

    /// <summary>The delegated voice scope.</summary>
    public string Scope { get; }

    /// <summary>Tests only: <see cref="HelloSeconds"/>.</summary>
    internal TimeSpan HelloTimeout
    {
        get => _broker.HelloTimeout;
        set => _broker.HelloTimeout = value;
    }

    /// <summary><c>config</c>: what the page needs to sign the person in.</summary>
    public JsonObject Config() => new()
    {
        ["tenantId"] = TenantId,
        ["clientId"] = PageClientId,
        ["scope"] = "api://" + PageClientId + "/" + Scope,
    };

    public void Dispose()
    {
        _verifier.Dispose();
        _ownedKeys?.Dispose();
    }

    /// <summary><c>socket</c> after the handshake: the session, the fatal message if it fails, and the close
    /// (<see cref="VoiceBroker"/>, with this instance's sign-in check).</summary>
    internal Task RunAsync(MessageSocket ws, CancellationToken aborted) => _broker.RunAsync(ws, aborted);

    /// <summary>Margo's sign-in check for the broker: the Entra token, then the instance's manager, then the call.</summary>
    private async Task<VoiceCall> OpenAsync(string userToken, CancellationToken cancellationToken)
    {
        var caller = await _verifier.VerifyAsync(userToken, cancellationToken).ConfigureAwait(false);
        var margoToken = await MargoTokenAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrEmpty(margoToken))
        {
            throw new InvalidOperationException("no agent token");
        }

        var manager = await LookUpManagerAsync(margoToken, cancellationToken).ConfigureAwait(false);
        if (manager is null || manager.Id != caller)
        {
            throw new TokenRejectedException("caller is not this instance's manager");
        }

        // Only now, for the manager: nobody else's sign-in is exchanged for anything.
        var principalToken = await PrincipalTokenAsync(userToken, cancellationToken).ConfigureAwait(false);

        var binding = new InstanceBinding(Instance.AgentIdentityId, Instance.AgentUserId, manager.Id);
        var (sync, preferences) = _orchestrator.StateSyncFor(binding);
        var root = _orchestrator.StateRoot;
        var options = _orchestrator.Options;
        var state = new StateCommands(binding.Account, root, preferences, new CallBudget(VoiceStateBudget), options.StateRecorder,
                                      cliCommand: options.StateCliCommand);

        async Task<JsonNode?> RunLocked(Func<CancellationToken, Task<JsonNode?>> work, CancellationToken token) =>
            (await sync.RunAsync(work, cancellationToken: token).ConfigureAwait(false)).Result;

        if (!_initialised.ContainsKey(binding.Account))
        {
            await RunLocked(async token =>
            {
                await Task.Run(() => binding.OpenLedger(root).Dispose(), token).ConfigureAwait(false);
                await state.InitialiseAsync(token).ConfigureAwait(false);
                return null;
            }, cancellationToken).ConfigureAwait(false);
            _initialised.TryAdd(binding.Account, true);
        }

        var tokens = new Dictionary<string, string?>(StringComparer.Ordinal) { [Subjects.Margo] = margoToken };
        if (!string.IsNullOrEmpty(principalToken))
        {
            tokens[Subjects.Principal] = principalToken;
        }

        var guard = new WorkIQGuard(binding, new TurnTokens(tokens), _orchestrator.Transport, recorder: options.GuardRecorder,
                                    budget: new CallBudget(VoiceCallBudget), principalAccess: options.PrincipalAccess)
        {
            FileHosts = options.FileHosts,
        };
        var engine = _orchestrator.Engine;
        var library = new SkillLibrary(engine.RepoRoot, preferences);
        var office = new OfficeReader(() => binding.OpenLedger(root));
        // The manager's open requests, read once under the lease, so a call knows what chat and email started.
        var digest = PyNode.AsString(await RunLocked(async token =>
            JsonValue.Create(await Task.Run(() => Margo.Cloud.Orchestrator.Requests.SafeDigest(binding.Account, root), token).ConfigureAwait(false)),
            cancellationToken).ConfigureAwait(false)) ?? Margo.Cloud.Orchestrator.Requests.NoRequests;
        var instructions = EngineTools.LoadInstructions(engine.RepoRoot, engine.TimeZone, library: library,
                                                        principalAccess: options.PrincipalAccess) + "\n\n" + VoiceSession.Addendum
                           + "\n\n" + RequestsAddendum + "\n" + digest + "\n";

        Task<JsonNode?> Dispatch(JsonNode? name, JsonNode? rawArguments, CancellationToken token) =>
            Margo.Cloud.Engine.Engine.DispatchAsync(name, rawArguments, RunModes.Attended, guard, office, library, state, cancellationToken: token);

        var tools = EngineTools.FunctionTools(RunModes.Attended, await guard.ServerToolsAsync(cancellationToken).ConfigureAwait(false));
        return new VoiceCall(instructions, tools, Dispatch, RunLocked, (_, result) => EngineTools.Clip(result, VoiceMaxOutputChars));
    }

    /// <summary>Margo's own Work IQ token (her agentic user token).</summary>
    private Task<string?> MargoTokenAsync(CancellationToken cancellationToken) =>
        _tokens.GetAgenticUserTokenAsync(TenantId, Instance.AgentIdentityId, Instance.AgentUserId, [WorkIQScope], cancellationToken);

    /// <summary>
    /// The manager's Work IQ token, on behalf of their sign-in, in <c>obo</c> mode. Only a sign-in for the blueprint can
    /// be exchanged; with a separate page app (<see cref="PageClientId"/>) there is none, and the manager's sources
    /// report blocked, as in a chat turn without an on-behalf-of handler.
    /// </summary>
    private async Task<string?> PrincipalTokenAsync(string userToken, CancellationToken cancellationToken)
    {
        if (_orchestrator.Options.PrincipalAccess != PrincipalAccessModes.Obo || !string.Equals(PageClientId, ClientId, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return await _tokens.AcquireTokenOnBehalfOfAsync([WorkIQScope], userToken, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The orchestrator's <c>_manager(event, margo_token)</c>: Margo's own token through the guard (budget 1,
    /// unattended), exactly as in a Teams turn. Throws <see cref="ManagerLookupFailedException"/> when the lookup fails.</summary>
    private async Task<Manager?> LookUpManagerAsync(string margoToken, CancellationToken cancellationToken)
    {
        var bootstrap = new InstanceBinding(Instance.AgentIdentityId, Instance.AgentUserId, Margo.Cloud.Orchestrator.Orchestrator.UnboundManager);
        var guard = new WorkIQGuard(bootstrap, new TurnTokens(new Dictionary<string, string?> { [Subjects.Margo] = margoToken }),
                                    _orchestrator.Transport, recorder: _orchestrator.Options.GuardRecorder, budget: new CallBudget(1));
        var arguments = new JsonObject { ["on_data_of"] = Subjects.Self, ["entityUrls"] = new JsonArray(ManagerDirectory.ManagerUrl) };
        var result = await guard.CallAsync("fetch", arguments, RunModes.Unattended, cancellationToken).ConfigureAwait(false);
        return ManagerDirectory.From(result);
    }
}

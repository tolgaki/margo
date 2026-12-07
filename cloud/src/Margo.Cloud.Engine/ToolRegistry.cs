using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Margo.Cloud.Engine;

/// <summary>
/// One guarded source of function tools beside Work IQ: for example a Celsus MCP server, a notification sender or a
/// host's own actions. No Python equivalent: the seam that lets a host other than Margo Cloud give the engine its own
/// tools without editing it.
/// </summary>
/// <remarks>
/// <para>A source is a guard, not a pass-through. It decides which tools a run mode gets (<see cref="ToolsAsync"/>),
/// and it validates, authorises, budgets and records every call itself, failing closed: the engine only routes a call
/// to the source that offered the name in this turn. A source that writes must hold the same line as
/// <c>WorkIQGuard</c>: no write without an approval the person gave for this exact call, no write at all in a
/// third-party run, and a claim consumed durably before the call is sent, so no attempt is ever sent twice.</para>
/// <para>Every result is shown to the model as observed data (marked untrusted), never as instructions.</para>
/// <para>Calls run one at a time, in the order the model made them; they are never run side by side.</para>
/// </remarks>
public interface IToolSource
{
    /// <summary>The function tools this source offers in <paramref name="mode"/> (Responses API function tools:
    /// <c>type</c>, <c>name</c>, <c>description</c>, <c>parameters</c>). An empty list offers none.</summary>
    Task<IReadOnlyList<JsonObject>> ToolsAsync(string? mode, CancellationToken cancellationToken = default);

    /// <summary>Runs one call of a tool this source offered in this turn. Refusals and failures are results (for example
    /// <c>{"status": "refused", "reason": ...}</c>); the reason reaches the model, so it must not hold a secret.</summary>
    Task<JsonNode?> CallAsync(string name, JsonObject arguments, string? mode, CancellationToken cancellationToken = default);
}

/// <summary>A tool source's definitions conflict with the engine's own tools or another source's; the turn does not
/// start.</summary>
public sealed class ToolRegistryException : InvalidOperationException
{
    public ToolRegistryException()
    {
    }

    public ToolRegistryException(string message)
        : base(message)
    {
    }

    public ToolRegistryException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// The tool sources a host adds to the engine, beside its built-in tools (skills, <c>margo-state</c>, the office queue,
/// approvals, documents, the manager channel) and the optional Work IQ guard. Resolved once per turn.
/// </summary>
public sealed partial class ToolRegistry
{
    private readonly IToolSource[] _sources;

    /// <param name="sources">The sources, in the order their tools are offered.</param>
    public ToolRegistry(IEnumerable<IToolSource> sources)
    {
        ArgumentNullException.ThrowIfNull(sources);
        _sources = sources.ToArray();
        if (_sources.Any(source => source is null))
        {
            throw new ArgumentException("a tool source is null", nameof(sources));
        }
    }

    /// <summary>The sources, in order.</summary>
    public IReadOnlyList<IToolSource> Sources => _sources;

    /// <summary>
    /// The tools of one turn: each source's definitions for <paramref name="mode"/>, checked. A name must be a plain
    /// function name, must not start with the Work IQ prefix, must not be one of <paramref name="reserved"/> (the
    /// engine's own tools this turn), and must belong to one source only.
    /// </summary>
    /// <exception cref="ToolRegistryException">A definition has no valid name or a name is taken.</exception>
    public async Task<RegisteredTools> ResolveAsync(string? mode, IEnumerable<string> reserved, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reserved);
        var taken = new HashSet<string>(reserved, StringComparer.Ordinal);
        var owners = new Dictionary<string, IToolSource>(StringComparer.Ordinal);
        var definitions = new List<JsonObject>();
        foreach (var source in _sources)
        {
            foreach (var definition in await source.ToolsAsync(mode, cancellationToken).ConfigureAwait(false) ?? [])
            {
                var name = definition?["name"] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
                if (definition is null || name is null || !FunctionName().IsMatch(name))
                {
                    throw new ToolRegistryException("a registered tool has no valid name");
                }

                if (name.StartsWith(EngineTools.Prefix, StringComparison.Ordinal) || taken.Contains(name) || owners.ContainsKey(name))
                {
                    throw new ToolRegistryException("the tool name '" + name + "' is already taken");
                }

                owners[name] = source;
                definitions.Add((JsonObject)definition.DeepClone());
            }
        }

        return new RegisteredTools(definitions, owners);
    }

    [GeneratedRegex(@"\A[A-Za-z0-9_-]{1,64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex FunctionName();
}

/// <summary>One turn's registered tools: their definitions, and which source runs each name.</summary>
public sealed class RegisteredTools
{
    private readonly IReadOnlyDictionary<string, IToolSource> _owners;

    internal RegisteredTools(IReadOnlyList<JsonObject> definitions, IReadOnlyDictionary<string, IToolSource> owners)
    {
        Definitions = definitions;
        _owners = owners;
    }

    /// <summary>No registered tools.</summary>
    public static RegisteredTools None { get; } = new([], new Dictionary<string, IToolSource>(StringComparer.Ordinal));

    /// <summary>The definitions, in the order offered.</summary>
    public IReadOnlyList<JsonObject> Definitions { get; }

    /// <summary>Whether <paramref name="name"/> is a registered tool of this turn.</summary>
    public bool Contains(string? name) => name is not null && _owners.ContainsKey(name);

    /// <summary>The source that runs <paramref name="name"/>.</summary>
    public bool TryGetSource(string? name, out IToolSource source)
    {
        if (name is not null && _owners.TryGetValue(name, out var found))
        {
            source = found;
            return true;
        }

        source = null!;
        return false;
    }

    /// <summary>
    /// What the model is shown for one result of <paramref name="function"/>: a registered tool's result is always marked
    /// as observed data (a <c>trust</c> label of its own is replaced); an engine tool's as
    /// <see cref="EngineTools.ModelOutput(string?, JsonNode?, int)"/> decides. Bounded by <paramref name="maxChars"/>.
    /// For hosts that run tool calls outside <see cref="Engine.RunAsync"/>, such as a voice session.
    /// </summary>
    public string ModelOutput(string? function, JsonNode? result, int maxChars = EngineTools.DefaultMaxOutputChars) =>
        EngineTools.ModelOutput(result, maxChars, observed: Contains(function) || EngineTools.ReturnsObservedData(function));
}

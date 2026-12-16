using Margo.Cloud.Orchestrator;
using Margo.Cloud.Voice;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Margo.Cloud.Host;

/// <summary>
/// Margo in the room: every <see cref="HostSettings.ListenMinutes"/> minutes, reads what was said in the rooms she is a
/// member of that she has not read yet, each room from its own checkpoint, and lets her tell her manager what matters (<see cref="Orchestrator.Orchestrator.ListenAsync"/>).
/// Then tells the manager about replies their requests are still waiting on past the follow-up time
/// (<see cref="Orchestrator.Orchestrator.FollowUpAsync"/>).
/// Runs only in per-instance hosting with the backchannel on; it needs the instance kept running
/// (<c>instanceMinReplicas</c> 1), since a container scaled to zero runs no timer.
/// </summary>
/// <remarks>Nothing here checks whether the instance is suspended, and nothing could: an instance cannot
/// read the route table. A suspended or retired instance has no container app (the provisioner removes
/// it, <c>Instances.Plan</c>), so this does not run for it.</remarks>
public sealed class RoomListener(Margo.Cloud.Orchestrator.Orchestrator orchestrator, IVoiceTokens tokens, HostSettings settings,
                                 ILoggerFactory loggers, TimeProvider time) : BackgroundService
{
    /// <summary>The longest a room is read back, after passes that could not read it.</summary>
    public static readonly TimeSpan MaxLookback = TimeSpan.FromHours(6);

    private readonly ILogger _logger = loggers.CreateLogger(MargoHost.LogCategory);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (settings.Instance is not { } instance || settings.ListenMinutes <= 0 || !settings.Backchannel)
        {
            return;
        }

        var interval = TimeSpan.FromMinutes(settings.ListenMinutes);
        var checkpoints = new RoomCheckpoints(time.GetUtcNow() - interval);
        using var timer = new PeriodicTimer(interval, time);
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            if (checkpoints.Clamp(time.GetUtcNow() - MaxLookback))
            {
                // What was said before this is never read: say so, rather than let a later quiet pass look complete.
                _logger.LogWarning("listening gave up on what rooms said before {Hours} hours ago, after passes that did not read it", MaxLookback.TotalHours);
            }

            Task<string?> Token(string kind) => kind == "margo"
                ? tokens.GetAgenticUserTokenAsync(settings.TenantId, instance.AgentIdentityId, instance.AgentUserId, [HostSettings.WorkIQScope], stoppingToken)
                : Task.FromResult<string?>(null);
            // Only what was read and observed moves a room's checkpoint (ListenAsync); a failed or skipped pass moves none.
            var pass = await orchestrator.ListenAsync(Token, checkpoints, stoppingToken).ConfigureAwait(false);
            if (_logger.IsEnabled(LogLevel.Information))
            {
                _logger.LogInformation("listen status={Status} rooms={Rooms} messages={Messages} notes={Notes} behind={Behind}", pass.Status, pass.Rooms, pass.Messages, pass.Notes, pass.Behind);
            }

            // Replies the manager's requests are still waiting on, past their follow-up time: one note to the manager.
            var reminded = await orchestrator.FollowUpAsync(Token, stoppingToken).ConfigureAwait(false);
            if (reminded > 0 && _logger.IsEnabled(LogLevel.Information))
            {
                _logger.LogInformation("follow-ups reminded={Reminded}", reminded);
            }
        }
    }
}

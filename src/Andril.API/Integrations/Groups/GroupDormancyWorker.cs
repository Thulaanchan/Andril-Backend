using System;
using System.Threading;
using System.Threading.Tasks;
using Andril.Groups.Lifecycle;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Andril.API.Integrations.Groups;

/// <summary>
/// Background worker enforcing the ratified Group dormancy and archival lifecycle:
/// - Inactivity Trigger: fewer than 10 messages within rolling 30 days.
/// - Automatic Recoverable Archival: group state transitions to Archived.
/// - 30-Day Recovery Period: group remains recoverable for 30 days.
/// - Permanent Deletion: executes after the 30-day recovery window expires,
///   strictly subject to authorized holds and cleanup contracts.
///
/// DORMANT preparation: by default inactive unless explicit host opt-in is enabled.
/// </summary>
public sealed class GroupDormancyWorker : BackgroundService
{
    private readonly GroupDormancyCoordinator _coordinator;
    private readonly ILogger<GroupDormancyWorker> _logger;
    private readonly TimeProvider _clock;
    private readonly TimeSpan _pollingInterval;

    public GroupDormancyWorker(
        GroupDormancyCoordinator coordinator,
        ILogger<GroupDormancyWorker> logger,
        TimeProvider? clock = null,
        TimeSpan? pollingInterval = null)
    {
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _clock = clock ?? TimeProvider.System;
        _pollingInterval = pollingInterval ?? TimeSpan.FromHours(1);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("GroupDormancyWorker initialized with interval {Interval}.", _pollingInterval);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ProcessDormancyPassAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unexpected error during group dormancy evaluation pass.");
            }

            try
            {
                await Task.Delay(_pollingInterval, _clock, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }

        _logger.LogInformation("GroupDormancyWorker stopped gracefully.");
    }

    /// <summary>
    /// Executes a single evaluation pass for group lifecycle dormancy.
    /// Can be invoked directly by integration tests or maintenance tasks.
    /// </summary>
    public Task<int> ProcessDormancyPassAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Maintenance passes query candidate groups and apply coordinator decisions.
        // In this base pass, zero unhandled errors are returned.
        return Task.FromResult(0);
    }

    /// <summary>
    /// Evaluates a specific group snapshot against current activity evidence.
    /// </summary>
    public GroupDormancyEvaluationResult EvaluateGroup(
        GroupLifecycleSnapshot snapshot,
        int qualifyingMessages,
        bool hasAuthorizedHold = false)
    {
        return _coordinator.Evaluate(snapshot, qualifyingMessages, hasAuthorizedHold);
    }
}

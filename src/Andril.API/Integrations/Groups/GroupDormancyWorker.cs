using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Andril.Groups.Entities;
using Andril.Groups.Lifecycle;
using Andril.Groups.Policies;
using Andril.Persistence.Repositories.Groups;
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
    public const int DefaultBatchSize = 50;

    private readonly GroupDormancyCoordinator _coordinator;
    private readonly ILogger<GroupDormancyWorker> _logger;
    private readonly TimeProvider _clock;
    private readonly TimeSpan _pollingInterval;
    private readonly int _batchSize;
    private readonly Func<int, CancellationToken, Task<IReadOnlyList<GroupLifecycleSnapshot>>>? _candidateProvider;
    private readonly Func<GroupLifecycleScope, CancellationToken, Task<GroupMessageActivity?>>? _activityProvider;
    private readonly Func<GroupLifecycleScope, Guid, long, CancellationToken, Task<GroupLifecycleDecision>>? _archivalAction;
    private readonly Func<GroupLifecycleScope, Guid, long, CancellationToken, Task<GroupLifecycleDecision>>? _deletionAction;
    private readonly Func<GroupLifecycleScope, CancellationToken, Task<bool>>? _holdChecker;
    private readonly Func<GroupLifecycleScope, CancellationToken, Task<bool>>? _cleanupChecker;
    private readonly Func<GroupLifecycleScope, long, GroupLifecycleOperation, Guid>? _requestIdGenerator;

    public GroupDormancyWorker(
        GroupDormancyCoordinator coordinator,
        ILogger<GroupDormancyWorker> logger,
        PostgresGroupLifecycleRepository lifecycleRepository,
        TimeProvider? clock = null,
        TimeSpan? pollingInterval = null,
        int batchSize = DefaultBatchSize,
        Func<int, CancellationToken, Task<IReadOnlyList<GroupLifecycleSnapshot>>>? candidateProvider = null,
        Func<GroupLifecycleScope, CancellationToken, Task<GroupMessageActivity?>>? activityProvider = null,
        Func<GroupLifecycleScope, long, GroupLifecycleOperation, Guid>? requestIdGenerator = null,
        Func<GroupLifecycleScope, Guid, long, CancellationToken, Task<GroupLifecycleDecision>>? deletionAction = null,
        Func<GroupLifecycleScope, CancellationToken, Task<bool>>? holdChecker = null,
        Func<GroupLifecycleScope, CancellationToken, Task<bool>>? cleanupChecker = null)
        : this(coordinator, logger, clock, pollingInterval, batchSize,
            candidateProvider ?? (lifecycleRepository is not null ? (batch, ct) => lifecycleRepository.GetDormancyCandidatesAsync(batch, ct) : null),
            activityProvider ?? (lifecycleRepository is not null ? (group, ct) => lifecycleRepository.GetMessageActivityEvidenceAsync(group, ct) : null),
            (group, reqId, rev, ct) => (lifecycleRepository ?? throw new ArgumentNullException(nameof(lifecycleRepository))).ArchiveAsync(group, reqId, rev, ct),
            requestIdGenerator,
            deletionAction ?? (lifecycleRepository is not null ? (group, reqId, rev, ct) => lifecycleRepository.CompleteDeletionAsync(group, reqId, rev, ct) : null),
            holdChecker,
            cleanupChecker)
    {
    }

    public GroupDormancyWorker(
        GroupDormancyCoordinator coordinator,
        ILogger<GroupDormancyWorker> logger,
        TimeProvider? clock = null,
        TimeSpan? pollingInterval = null,
        int batchSize = DefaultBatchSize,
        Func<int, CancellationToken, Task<IReadOnlyList<GroupLifecycleSnapshot>>>? candidateProvider = null,
        Func<GroupLifecycleScope, CancellationToken, Task<GroupMessageActivity?>>? activityProvider = null,
        Func<GroupLifecycleScope, Guid, long, CancellationToken, Task<GroupLifecycleDecision>>? archivalAction = null,
        Func<GroupLifecycleScope, long, GroupLifecycleOperation, Guid>? requestIdGenerator = null,
        Func<GroupLifecycleScope, Guid, long, CancellationToken, Task<GroupLifecycleDecision>>? deletionAction = null,
        Func<GroupLifecycleScope, CancellationToken, Task<bool>>? holdChecker = null,
        Func<GroupLifecycleScope, CancellationToken, Task<bool>>? cleanupChecker = null)
    {
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _clock = clock ?? TimeProvider.System;
        _pollingInterval = pollingInterval ?? TimeSpan.FromHours(1);
        _batchSize = batchSize > 0 ? batchSize : DefaultBatchSize;
        _candidateProvider = candidateProvider;
        _activityProvider = activityProvider;
        _archivalAction = archivalAction;
        _deletionAction = deletionAction;
        _holdChecker = holdChecker;
        _cleanupChecker = cleanupChecker;
        _requestIdGenerator = requestIdGenerator;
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
    /// Executes a single evaluation pass for group lifecycle dormancy across bounded candidate groups.
    /// Can be invoked directly by integration tests or maintenance tasks.
    /// </summary>
    public async Task<int> ProcessDormancyPassAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (_candidateProvider is null)
        {
            _logger.LogDebug("No candidate provider configured for dormancy pass; skipping.");
            return 0;
        }

        var candidates = await _candidateProvider(_batchSize, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        if (candidates is null || candidates.Count == 0)
        {
            return 0;
        }

        var processedGroupIds = new HashSet<Guid>();
        var candidatesEvaluated = 0;

        foreach (var candidate in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (candidate?.Group?.GroupId is not Guid groupId || groupId == Guid.Empty)
            {
                continue;
            }

            // Prevent duplicate processing within the same pass
            if (!processedGroupIds.Add(groupId))
            {
                continue;
            }

            // Validate snapshot integrity and module isolation (Classrooms, Clubs, Zones)
            if (!GroupLifecyclePolicy.Valid(candidate))
            {
                continue;
            }

            var module = candidate.Group.Scope.Module;
            if (string.IsNullOrWhiteSpace(module) ||
                (!string.Equals(module, "social", StringComparison.OrdinalIgnoreCase) &&
                 !string.Equals(module, "learning", StringComparison.OrdinalIgnoreCase) &&
                 !string.Equals(module, "hobbies", StringComparison.OrdinalIgnoreCase)))
            {
                // Strict cross-module isolation: reject unsupported or cross-module boundary groups
                continue;
            }

            // Inactive group evaluation requires authoritative message activity evidence
            if (candidate.State == GroupLifecycleState.Active)
            {
                if (_activityProvider is null)
                {
                    _logger.LogWarning("Missing M4 activity authority for active group {GroupId}; fail-closed.", groupId);
                    continue;
                }

                GroupMessageActivity? activity;
                try
                {
                    activity = await _activityProvider(candidate.Group, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error retrieving M4 activity evidence for group {GroupId}; fail-closed.", groupId);
                    continue;
                }

                if (activity is null || !activity.EligibleForEvaluation || activity.Group != candidate.Group)
                {
                    _logger.LogWarning("Ineligible or unavailable activity evidence for group {GroupId}; skipping.", groupId);
                    continue;
                }

                var qualifyingMessages = (int)Math.Clamp(activity.QualifyingMessageCount, 0, int.MaxValue);
                var evaluation = _coordinator.Evaluate(candidate, qualifyingMessages);

                if (evaluation.Action == GroupDormancyAction.Archive)
                {
                    if (_archivalAction is not null)
                    {
                        var requestId = _requestIdGenerator?.Invoke(candidate.Group, candidate.Revision, GroupLifecycleOperation.Archive)
                            ?? CreateStableRequestId(candidate.Group.GroupId, candidate.Group.Scope.Module, candidate.Revision, "archive");
                        try
                        {
                            var decision = await _archivalAction(candidate.Group, requestId, candidate.Revision, cancellationToken);
                            if (decision.Outcome == GroupLifecycleOutcome.Applied)
                            {
                                candidatesEvaluated++;
                                _logger.LogInformation("Group {GroupId} successfully transitioned to recoverable archive (Revision {Revision}).",
                                    groupId, decision.Next?.Revision ?? (candidate.Revision + 1));
                            }
                            else if (decision.Outcome == GroupLifecycleOutcome.AlreadyApplied)
                            {
                                _logger.LogInformation("Group {GroupId} archival request was already applied idempotently (Revision {Revision}).",
                                    groupId, decision.Next?.Revision ?? candidate.Revision);
                            }
                            else
                            {
                                _logger.LogWarning("Archival transition for group {GroupId} not applied: {Outcome}", groupId, decision.Outcome);
                            }
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            _logger.LogError(ex, "Transactional failure during archival for group {GroupId}; fail-closed.", groupId);
                        }
                    }
                    else
                    {
                        candidatesEvaluated++;
                        _logger.LogInformation("Group {GroupId} evaluated for recoverable archival: {Reason}", groupId, evaluation.Reason);
                    }
                }
            }
            else if (candidate.State == GroupLifecycleState.Archived)
            {
                bool? hasHold = null;
                if (_holdChecker is not null)
                {
                    try
                    {
                        hasHold = await _holdChecker(candidate.Group, cancellationToken);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "M6 hold check failed for group {GroupId}; fail-closed.", groupId);
                        hasHold = true;
                    }
                }

                bool? hasCleanup = null;
                if (_cleanupChecker is not null)
                {
                    try
                    {
                        hasCleanup = await _cleanupChecker(candidate.Group, cancellationToken);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "M4/M2 cleanup check failed for group {GroupId}; fail-closed.", groupId);
                        hasCleanup = false;
                    }
                }

                var evaluation = _coordinator.Evaluate(candidate, qualifyingMessageCount: 0, hasAuthorizedHold: hasHold, hasCleanupAcceptance: hasCleanup);
                if (evaluation.Action == GroupDormancyAction.PermanentlyDelete)
                {
                    if (_deletionAction is not null)
                    {
                        var requestId = _requestIdGenerator?.Invoke(candidate.Group, candidate.Revision, GroupLifecycleOperation.CompleteDeletion)
                            ?? CreateStableRequestId(candidate.Group.GroupId, candidate.Group.Scope.Module, candidate.Revision, "complete_deletion");
                        try
                        {
                            var decision = await _deletionAction(candidate.Group, requestId, candidate.Revision, cancellationToken);
                            if (decision.Outcome == GroupLifecycleOutcome.Applied)
                            {
                                candidatesEvaluated++;
                                _logger.LogInformation("Group {GroupId} successfully permanently deleted (Revision {Revision}).",
                                    groupId, decision.Next?.Revision ?? (candidate.Revision + 1));
                            }
                            else if (decision.Outcome == GroupLifecycleOutcome.AlreadyApplied)
                            {
                                _logger.LogInformation("Group {GroupId} deletion request was already applied idempotently (Revision {Revision}).",
                                    groupId, decision.Next?.Revision ?? candidate.Revision);
                            }
                            else
                            {
                                _logger.LogWarning("Permanent deletion for group {GroupId} not applied: {Outcome}", groupId, decision.Outcome);
                            }
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            _logger.LogError(ex, "Transactional failure during permanent deletion for group {GroupId}; fail-closed.", groupId);
                        }
                    }
                    else
                    {
                        candidatesEvaluated++;
                        _logger.LogInformation("Archived group {GroupId} evaluated for permanent deletion: {Reason}", groupId, evaluation.Reason);
                    }
                }
                else if (evaluation.Action != GroupDormancyAction.None)
                {
                    candidatesEvaluated++;
                    _logger.LogInformation("Archived group {GroupId} evaluated for lifecycle transition: {Action} ({Reason})",
                        groupId, evaluation.Action, evaluation.Reason);
                }
            }
        }

        return candidatesEvaluated;
    }

    /// <summary>
    /// Evaluates a specific group snapshot against current activity evidence.
    /// </summary>
    public GroupDormancyEvaluationResult EvaluateGroup(
        GroupLifecycleSnapshot snapshot,
        int qualifyingMessages,
        bool hasAuthorizedHold = false,
        bool hasCleanupAcceptance = true)
    {
        return _coordinator.Evaluate(snapshot, qualifyingMessages, hasAuthorizedHold, hasCleanupAcceptance);
    }

    /// <summary>
    /// Generates a deterministic, reproducible request identity for a group lifecycle operation at a specific revision,
    /// ensuring idempotent retries and preventing duplicate state transitions across multi-instance runs.
    /// </summary>
    public static Guid CreateStableRequestId(Guid groupId, string module, long revision, string operation)
    {
        if (groupId == Guid.Empty || string.IsNullOrWhiteSpace(module) || revision <= 0)
        {
            return Guid.NewGuid();
        }

        var input = $"{groupId:D}:{module.ToLowerInvariant()}:{revision}:{operation.ToLowerInvariant()}";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        Span<byte> guidBytes = stackalloc byte[16];
        hash.AsSpan(0, 16).CopyTo(guidBytes);
        return new Guid(guidBytes);
    }
}

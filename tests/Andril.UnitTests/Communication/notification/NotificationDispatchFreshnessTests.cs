using Andril.Communication.Interfaces;
using Andril.Communication.Notifications;
using Andril.Communication.Services;
using Xunit;

namespace Andril.UnitTests.Communication.Notifications;

/// <summary>
/// D15-A06: deterministic final-read regressions against the real orchestrator.
/// Synthetic readers/sender; no account authority, database or provider is activated.
/// </summary>
public sealed class NotificationDispatchFreshnessTests
{
    public static IEnumerable<object[]> ChangedEvidenceCases()
    {
        foreach (var module in Enum.GetValues<NotificationModule>())
        for (var change = 0; change < 7; change++)
            yield return new object[] { module, change };
    }

    [Theory]
    [MemberData(nameof(ChangedEvidenceCases))]
    public async Task EvidenceChangedDuringDeviceCheck_DeniesWithoutSending(
        NotificationModule module, int change)
    {
        var f = new Fixture(module);
        var otherModule = module == NotificationModule.Learning
            ? NotificationModule.Hobbies : NotificationModule.Learning;
        var foreignModule = new NotificationModuleScope(otherModule, f.Scope.RecipientModuleProfileId);
        var foreignProfile = new NotificationModuleScope(module, Guid.NewGuid());
        f.Devices.BeforeReturn = () =>
        {
            switch (change)
            {
                case 0: f.Access.Current = null; break;
                case 1: f.Access.Current = foreignModule; break;
                case 2: f.Access.Current = foreignProfile; break;
                case 3: f.Preferences.Current = null; break;
                case 4: f.Preferences.Current = new(f.Scope, true, false, true); break;
                case 5: f.Preferences.Current = new(foreignModule, true, true, true); break;
                case 6: f.Preferences.Current = new(foreignProfile, true, true, true); break;
            }
        };

        var result = await f.SendAsync();

        Assert.Equal(NotificationPushOutcome.NotSent, result.Outcome);
        Assert.False(result.WasAccepted);
        Assert.Equal(0, f.Sender.Calls);
        Assert.Equal(1, f.Devices.Calls);
        Assert.Equal(2, f.Access.Calls);
        Assert.Equal(change < 3 ? 1 : 2, f.Preferences.Calls);
    }

    public static IEnumerable<object[]> FailureCases()
    {
        foreach (var module in Enum.GetValues<NotificationModule>())
        foreach (var preferences in new[] { false, true })
        for (var failure = 0; failure < 4; failure++)
            yield return new object[] { module, preferences, failure };
    }

    [Theory]
    [MemberData(nameof(FailureCases))]
    public async Task FinalReadFailure_NeverCallsSenderOrExposesDependencyDetails(
        NotificationModule module, bool preferences, int failure)
    {
        var f = new Fixture(module);
        using var caller = new CancellationTokenSource();
        using var dependency = new CancellationTokenSource();
        dependency.Cancel();

        Task<T> Fail<T>(T value)
        {
            return failure switch
            {
                0 => throw new InvalidOperationException("SYNTHETIC_PRIVATE_DIAGNOSTIC"),
                1 => Task.FromException<T>(new InvalidOperationException("SYNTHETIC_PRIVATE_DIAGNOSTIC")),
                2 => Task.FromCanceled<T>(dependency.Token),
                _ => CancelCaller(value)
            };
        }

        Task<T> CancelCaller<T>(T value)
        {
            caller.Cancel();
            // The reader ignores cancellation and returns positive evidence.
            return Task.FromResult(value);
        }

        if (preferences)
            f.Preferences.FinalRead = () => Fail(f.Preferences.Current);
        else
            f.Access.FinalRead = () => Fail(f.Access.Current);

        if (failure == 3)
        {
            var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => f.SendAsync(caller.Token));
            Assert.Equal(caller.Token, error.CancellationToken);
            Assert.DoesNotContain("SYNTHETIC_PRIVATE_DIAGNOSTIC", error.Message);
        }
        else
        {
            var result = await f.SendAsync(caller.Token);
            Assert.Equal(NotificationPushOutcome.NotSent, result.Outcome);
            Assert.False(result.WasAccepted);
        }

        Assert.Equal(2, f.Access.Calls);
        Assert.Equal(preferences ? 2 : 1, f.Preferences.Calls);
        Assert.Equal(1, f.Devices.Calls);
        Assert.Equal(0, f.Sender.Calls);
    }

    [Theory]
    [InlineData(NotificationModule.Learning, false)]
    [InlineData(NotificationModule.Learning, true)]
    [InlineData(NotificationModule.Hobbies, false)]
    [InlineData(NotificationModule.Hobbies, true)]
    [InlineData(NotificationModule.Social, false)]
    [InlineData(NotificationModule.Social, true)]
    public async Task PendingFinalRead_IsAwaitedBeforeExactlyOneAuthorizedSend(
        NotificationModule module, bool preferences)
    {
        var f = new Fixture(module);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var timeout = TimeSpan.FromSeconds(10);
        using var caller = new CancellationTokenSource();
        async Task<T> Pause<T>(T value)
        {
            entered.TrySetResult();
            await release.Task;
            return value;
        }

        if (preferences)
            f.Preferences.FinalRead = () => Pause(f.Preferences.Current);
        else
            f.Access.FinalRead = () => Pause(f.Access.Current);

        var operation = f.SendAsync(caller.Token);
        try
        {
            await entered.Task.WaitAsync(timeout);
            Assert.False(operation.IsCompleted);
            Assert.Equal(0, f.Sender.Calls);
            release.SetResult();
            var result = await operation.WaitAsync(timeout);
            Assert.Equal(NotificationPushOutcome.ProviderAccepted, result.Outcome);
            Assert.Equal(1, f.Sender.Calls);
            Assert.Equal(2, f.Access.Calls);
            Assert.Equal(2, f.Preferences.Calls);
            Assert.Equal(f.Scope, f.Sender.LastRequest!.RecipientScope);
            Assert.Equal(f.DeviceId, f.Sender.LastRequest.DeviceRegistrationId);
            Assert.Equal(f.Notification.Id, f.Sender.LastRequest.NotificationId);
        }
        finally
        {
            caller.Cancel();
            release.TrySetResult();
            // Observe completion on assertion failure as well as success.
            try { await operation.WaitAsync(timeout); }
            catch (OperationCanceledException) { }
        }
    }

    private sealed class Fixture
    {
        public Guid AccountId { get; } = Guid.NewGuid();
        public Guid DeviceId { get; } = Guid.NewGuid();
        public NotificationModuleScope Scope { get; }
        public NotificationEntry Notification { get; }
        public AccessReader Access { get; }
        public PreferenceReader Preferences { get; }
        public DeviceReader Devices { get; } = new();
        public Sender Sender { get; } = new();
        private NotificationPushOrchestrationService Service { get; }

        public Fixture(NotificationModule module)
        {
            Scope = new(module, Guid.NewGuid());
            Notification = new(Guid.NewGuid(), Scope, "message", "New Message", null, DateTimeOffset.UtcNow);
            Access = new(AccountId, Scope);
            Preferences = new(Scope);
            Service = new(Access, new Repository(Notification), Preferences, Devices, Sender);
        }

        public Task<NotificationPushResult> SendAsync(CancellationToken ct = default) =>
            Service.TrySendAsync(AccountId, Scope.Module, Notification.Id, DeviceId, ct);
    }

    private sealed class AccessReader(Guid accountId, NotificationModuleScope scope) : INotificationRecipientAccessReader
    {
        private NotificationModuleScope OriginalScope { get; } = scope;
        public NotificationModuleScope? Current { get; set; } = scope;
        public Func<Task<NotificationModuleScope?>>? FinalRead { get; set; }
        public int Calls { get; private set; }
        public Task<NotificationModuleScope?> ResolveOwnedActiveScopeAsync(
            Guid account, NotificationModule module, CancellationToken ct = default)
        {
            Assert.Equal(accountId, account);
            Assert.Equal(OriginalScope.Module, module);
            Calls++;
            return Calls == 2 && FinalRead is not null ? FinalRead() : Task.FromResult(Current);
        }
    }

    private sealed class PreferenceReader(NotificationModuleScope scope) : INotificationChannelPreferenceReader
    {
        private NotificationModuleScope OriginalScope { get; } = scope;
        public NotificationChannelPreferences? Current { get; set; } = new(scope, true, true, false);
        public Func<Task<NotificationChannelPreferences?>>? FinalRead { get; set; }
        public int Calls { get; private set; }
        public Task<NotificationChannelPreferences?> GetForScopeAsync(NotificationModuleScope actual, CancellationToken ct = default)
        {
            Assert.Equal(OriginalScope, actual);
            Calls++;
            return Calls == 2 && FinalRead is not null ? FinalRead() : Task.FromResult(Current);
        }
    }

    private sealed class DeviceReader : INotificationDeviceRegistrationAccessReader
    {
        public Action? BeforeReturn { get; set; }
        public int Calls { get; private set; }
        public Task<bool> IsAuthorizedActiveRegistrationAsync(Guid accountId, NotificationPushRequest request,
            CancellationToken ct = default)
        {
            Calls++;
            BeforeReturn?.Invoke();
            return Task.FromResult(true);
        }
    }

    private sealed class Sender : INotificationPushSender
    {
        public int Calls { get; private set; }
        public NotificationPushRequest? LastRequest { get; private set; }
        public Task<NotificationPushResult> SendAsync(NotificationPushRequest request, CancellationToken ct = default)
        {
            Calls++;
            LastRequest = request;
            return Task.FromResult(new NotificationPushResult(NotificationPushOutcome.ProviderAccepted));
        }
    }

    private sealed class Repository(NotificationEntry entry) : INotificationRepository
    {
        public Task<NotificationEntry?> FindAsync(NotificationModuleScope scope, Guid id, CancellationToken ct = default) =>
            Task.FromResult<NotificationEntry?>(entry);
        public Task AddAsync(NotificationEntry notification, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<NotificationEntry>> ListLatestAsync(NotificationModuleScope scope, int maxItems,
            CancellationToken ct = default) => throw new NotSupportedException();
        public Task<bool> TryMarkReadAsync(NotificationModuleScope scope, Guid id, DateTimeOffset readAtUtc,
            CancellationToken ct = default) => throw new NotSupportedException();
    }
}

using System;
using System.Threading;
using System.Threading.Tasks;
using Andril.API.Integrations.Groups;
using Andril.Groups.Entities;
using Andril.Groups.Lifecycle;
using Andril.Groups.Policies;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Andril.IntegrationTests.Groups;

public sealed class GroupDormancyWorkerTests
{
    private sealed class TestClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    [Fact]
    public void Constructor_WithNullArguments_ThrowsArgumentNullException()
    {
        var coordinator = new GroupDormancyCoordinator();
        var logger = NullLogger<GroupDormancyWorker>.Instance;

        Assert.Throws<ArgumentNullException>(() => new GroupDormancyWorker(null!, logger));
        Assert.Throws<ArgumentNullException>(() => new GroupDormancyWorker(coordinator, null!));
    }

    [Fact]
    public async Task ProcessDormancyPassAsync_ExecutesWithoutException()
    {
        var coordinator = new GroupDormancyCoordinator();
        var logger = NullLogger<GroupDormancyWorker>.Instance;
        var worker = new GroupDormancyWorker(coordinator, logger);

        var count = await worker.ProcessDormancyPassAsync(CancellationToken.None);
        Assert.Equal(0, count);
    }

    [Fact]
    public void EvaluateGroup_WhenInactive_ReturnsArchive()
    {
        var now = new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);
        var clock = new TestClock(now);
        var coordinator = new GroupDormancyCoordinator(clock);
        var logger = NullLogger<GroupDormancyWorker>.Instance;
        var worker = new GroupDormancyWorker(coordinator, logger, clock);

        var scope = new GroupLifecycleScope(Guid.NewGuid(), new GroupModuleScope("social", GroupKind.Zone));
        var snapshot = new GroupLifecycleSnapshot(scope, GroupLifecycleState.Active, 1);

        var result = worker.EvaluateGroup(snapshot, qualifyingMessages: 3);

        Assert.Equal(GroupDormancyAction.Archive, result.Action);
        Assert.Equal(now.AddDays(30), result.RecoveryExpiresAtUtc);
    }

    [Fact]
    public async Task Worker_RespectsCancellationToken()
    {
        var coordinator = new GroupDormancyCoordinator();
        var logger = NullLogger<GroupDormancyWorker>.Instance;
        var worker = new GroupDormancyWorker(coordinator, logger, pollingInterval: TimeSpan.FromMilliseconds(50));

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await worker.StartAsync(cts.Token);
        await worker.StopAsync(CancellationToken.None);
    }
}

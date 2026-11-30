using System;
using System.Threading;
using System.Threading.Tasks;
using Andril.Learning.Interfaces;
using Andril.Persistence.DbContexts;
using Andril.Persistence.Repositories.Learning;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Andril.UnitTests.Learning;

public sealed class PostgresLearningSkillCatalogueReaderTests
{
    [Fact]
    public void Constructor_WithNullOptions_ThrowsArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(() => new PostgresLearningSkillCatalogueReader(null!));
    }

    [Fact]
    public async Task ReadCurrentAsync_WhenCancelled_ThrowsOperationCanceledException()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var options = new DbContextOptionsBuilder<LearningDbContext>()
            .UseNpgsql("Host=127.0.0.1;Database=test;Username=test;Password=test")
            .Options;

        var reader = new PostgresLearningSkillCatalogueReader(options);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reader.ReadCurrentAsync(cts.Token));
    }

    [Fact]
    public async Task ReadCurrentAsync_WhenDatabaseFails_FailsClosedWithUnavailable()
    {
        // Invalid connection string will throw when opening
        var options = new DbContextOptionsBuilder<LearningDbContext>()
            .UseNpgsql("Host=invalid_host;Database=invalid_db;Username=test;Password=test")
            .Options;

        var reader = new PostgresLearningSkillCatalogueReader(options);
        var result = await reader.ReadCurrentAsync();

        Assert.Equal(LearningSkillCatalogueReadState.Unavailable, result.State);
        Assert.Null(result.Catalogue);
        Assert.Null(result.Revision);
    }
}

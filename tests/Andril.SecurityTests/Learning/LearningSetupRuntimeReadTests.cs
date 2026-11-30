using System.Text.Json;
using Andril.API.Controllers.Learning;
using Andril.API.Extensions;
using Andril.Common.Accounts.Profiles;
using Andril.Learning.Interfaces;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Andril.SecurityTests.Learning;

public sealed class LearningSetupRuntimeReadTests
{
    [Fact]
    public void DefaultDisabledAndMissingRestrictedRoleFailClosed()
    {
        var services=new ServiceCollection();services.AddVerifiedLearningSetupRead(new ConfigurationBuilder().Build());Assert.Empty(services);
        var config=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{{"Learning:SetupRead:Enabled","true"}}).Build();Assert.Throws<InvalidOperationException>(()=>services.AddVerifiedLearningSetupRead(config));Assert.Empty(services);
    }
    [Fact]
    public void ReadRegistrationCannotSupplyCatalogueMutationOrFakeM2Authority()
    {
        var config=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{{"Learning:SetupRead:Enabled","true"},{"Learning:SetupRead:RuntimeRole","restricted_metadata"}}).Build();
        var services=new ServiceCollection();services.AddVerifiedLearningSetupRead(config);Assert.Equal(ServiceLifetime.Scoped,Assert.Single(services,s=>s.ServiceType==typeof(ILearningSetupSnapshotReader)).Lifetime);
        Assert.DoesNotContain(services,s=>s.ServiceType==typeof(ILearningSkillCatalogueReader)||s.ServiceType==typeof(ILearningSetupRepository)||s.ServiceType==typeof(IPrivateProfileService));
        using var provider=services.BuildServiceProvider();using var scope=provider.CreateScope();Assert.Throws<InvalidOperationException>(()=>scope.ServiceProvider.GetRequiredService<ILearningSetupSnapshotReader>());
    }
    [Fact]
    public async Task OpenApiExposesOnlyPersistedReadAndExistingResponseSchema()
    {
        var builder=WebApplication.CreateBuilder(new WebApplicationOptions{EnvironmentName="Testing"});builder.WebHost.UseTestServer();builder.Configuration.AddInMemoryCollection(new Dictionary<string,string?>{{"Learning:SetupRead:Enabled","true"},{"Learning:SetupRead:RuntimeRole","restricted_metadata"}});
        builder.Services.AddAuthorization();builder.Services.AddVerifiedLearningSetupRead(builder.Configuration);builder.Services.AddControlledLearningSetupOpenApi();await using var app=builder.Build();app.MapVerifiedLearningSetupRead();app.MapOpenApi();await app.StartAsync();
        using var http=app.GetTestClient();using var json=JsonDocument.Parse(await http.GetStringAsync("/openapi/v1.json"));var paths=json.RootElement.GetProperty("paths");var setup=paths.GetProperty("/api/v1/learning/setup");Assert.True(setup.TryGetProperty("get",out var read));Assert.False(setup.TryGetProperty("put",out _));Assert.True(read.GetProperty("responses").TryGetProperty("503",out _));Assert.True(read.GetProperty("responses").GetProperty("200").TryGetProperty("content",out _));Assert.DoesNotContain(paths.EnumerateObject(),p=>p.Name.Contains("goals")||p.Name.Contains("selections")||p.Name.Contains("home"));
    }
}

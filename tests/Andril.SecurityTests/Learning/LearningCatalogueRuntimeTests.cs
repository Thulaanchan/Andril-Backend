using System.Text.Json;
using Andril.API.Controllers.Learning;
using Andril.API.Extensions;
using Andril.Learning.Interfaces;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Andril.SecurityTests.Learning;

public sealed class LearningCatalogueRuntimeTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HomeAndSetupRegistrationIsExplicitAndCannotSupplyAdministratorOrM2Authority(bool enabled)
    {
        var config=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{
            {"Learning:Home:Enabled",enabled.ToString()},{"Learning:Home:RuntimeRole","restricted_home"},
            {"Learning:Setup:Enabled",enabled.ToString()},{"Learning:Setup:RuntimeRole","restricted_setup"},
            {"Learning:Catalogue:Enabled",enabled.ToString()},{"Learning:Catalogue:RuntimeRole","restricted_catalogue"},
            {"Learning:SetupRead:Enabled",enabled.ToString()},{"Learning:SetupRead:RuntimeRole","restricted_read"}}).Build();
        var builder=WebApplication.CreateBuilder(new WebApplicationOptions{EnvironmentName="Production"});builder.Services.AddAuthorization();
        builder.Services.AddVerifiedLearningCatalogue(config);builder.Services.AddVerifiedLearningHome(config);builder.Services.AddVerifiedLearningSetupRead(config);builder.Services.AddVerifiedLearningSetup(config);
        Assert.DoesNotContain(builder.Services,s=>s.ServiceType==typeof(ILearningCatalogueCurationAuthority)||s.ServiceType==typeof(ILearningCataloguePublisher)||s.ServiceType==typeof(Andril.Common.Accounts.Profiles.IPrivateProfileService));
        await using var app=builder.Build();app.MapVerifiedLearningCatalogue();app.MapVerifiedLearningHome();app.MapVerifiedLearningSetupRead();app.MapVerifiedLearningSetup();
        var endpoints=((Microsoft.AspNetCore.Routing.IEndpointRouteBuilder)app).DataSources.SelectMany(x=>x.Endpoints).OfType<Microsoft.AspNetCore.Routing.RouteEndpoint>().ToArray();
        Assert.Equal(enabled?7:0,endpoints.Length);Assert.All(endpoints,x=>Assert.NotEmpty(x.Metadata.GetOrderedMetadata<Microsoft.AspNetCore.Authorization.IAuthorizeData>()));
    }
    [Fact]
    public void SetupRequiresCatalogueAndPersistedReadAndHomeRequiresRestrictedRole()
    {
        var services=new ServiceCollection();var config=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{{"Learning:Home:Enabled","true"},{"Learning:Setup:Enabled","true"},{"Learning:Setup:RuntimeRole","role"}}).Build();
        Assert.Throws<InvalidOperationException>(()=>services.AddVerifiedLearningHome(config));Assert.Throws<InvalidOperationException>(()=>services.AddVerifiedLearningSetup(config));Assert.Empty(services);
    }
    [Fact]
    public async Task ProductionSetupOpenApiRequiresIntentHeaderAndExistingStrictDtos()
    {
        var builder=WebApplication.CreateBuilder(new WebApplicationOptions{EnvironmentName="Testing"});builder.WebHost.UseTestServer();builder.Services.AddAuthorization();
        var config=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{{"Learning:Setup:Enabled","true"},{"Learning:Setup:RuntimeRole","restricted_setup"},{"Learning:Catalogue:Enabled","true"},{"Learning:SetupRead:Enabled","true"}}).Build();
        builder.Services.AddVerifiedLearningSetup(config);await using var app=builder.Build();app.MapVerifiedLearningSetup();app.MapOpenApi();await app.StartAsync();
        using var http=app.GetTestClient();using var json=JsonDocument.Parse(await http.GetStringAsync("/openapi/v1.json"));var paths=json.RootElement.GetProperty("paths");Assert.Equal(3,paths.EnumerateObject().Count());
        foreach(var path in paths.EnumerateObject())foreach(var operation in path.Value.EnumerateObject()){
            var intent=Assert.Single(operation.Value.GetProperty("parameters").EnumerateArray(),x=>x.GetProperty("name").GetString()=="Idempotency-Key");Assert.True(intent.GetProperty("required").GetBoolean());
            Assert.True(operation.Value.GetProperty("responses").TryGetProperty("409",out _));Assert.True(operation.Value.TryGetProperty("requestBody",out _));}
        var properties=json.RootElement.GetProperty("components").GetProperty("schemas").GetProperty("LearningSelectionUpdateRequest").GetProperty("properties");
        Assert.Equal(new[]{"expectedRevision","learningSkills","teachingSkills"},properties.EnumerateObject().Select(x=>x.Name).OrderBy(x=>x));
    }
    [Fact]
    public void DefaultDisabledAndRoleRequiredWithoutInventedCurationOrSetupPermissions()
    {
        var services=new ServiceCollection();services.AddVerifiedLearningCatalogue(new ConfigurationBuilder().Build());Assert.Empty(services);
        var settings=new Dictionary<string,string?>{{"Learning:Catalogue:Enabled","true"}};
        Assert.Throws<InvalidOperationException>(()=>services.AddVerifiedLearningCatalogue(new ConfigurationBuilder().AddInMemoryCollection(settings).Build()));Assert.Empty(services);
        settings["Learning:Catalogue:RuntimeRole"]="restricted_catalogue";
        services.AddVerifiedLearningCatalogue(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
        Assert.Equal(ServiceLifetime.Scoped,Assert.Single(services,x=>x.ServiceType==typeof(ILearningCataloguePublicationReader)).Lifetime);
        Assert.DoesNotContain(services,x=>x.ServiceType==typeof(ILearningCataloguePublisher)||x.ServiceType==typeof(ILearningCatalogueCurationAuthority)||x.ServiceType==typeof(ILearningSetupMutationRepository));
        using var provider=services.BuildServiceProvider();using var scope=provider.CreateScope();Assert.Throws<InvalidOperationException>(()=>scope.ServiceProvider.GetRequiredService<ILearningCataloguePublicationReader>());
    }
    [Fact]
    public async Task VersionedOpenApiAdvertisesReadOnlySafeSchemaWithoutAdminOrProfileFields()
    {
        var builder=WebApplication.CreateBuilder(new WebApplicationOptions{EnvironmentName="Testing"});builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string,string?>{{"Learning:Catalogue:Enabled","true"},{"Learning:Catalogue:RuntimeRole","restricted_catalogue"}});
        builder.Services.AddAuthorization();builder.Services.AddVerifiedLearningCatalogue(builder.Configuration);builder.Services.AddControlledLearningSetupOpenApi();
        await using var app=builder.Build();app.MapVerifiedLearningCatalogue();app.MapOpenApi();await app.StartAsync();using var http=app.GetTestClient();
        using var json=JsonDocument.Parse(await http.GetStringAsync("/openapi/v1.json"));var paths=json.RootElement.GetProperty("paths");Assert.Single(paths.EnumerateObject());
        var path=paths.GetProperty("/api/v1/learning/catalogue/skills");Assert.Single(path.EnumerateObject());var get=path.GetProperty("get");
        foreach(var status in new[]{"200","401","403","503"})Assert.True(get.GetProperty("responses").TryGetProperty(status,out _));
        var schemas=json.RootElement.GetProperty("components").GetProperty("schemas");var response=schemas.GetProperty("LearningCatalogueResponse").GetProperty("properties");
        Assert.Equal(new[]{"categories","revision","skills"},response.EnumerateObject().Select(x=>x.Name).OrderBy(x=>x));
        Assert.Equal(new[]{"categoryId","name","skillId"},schemas.GetProperty("LearningCatalogueSkillDto").GetProperty("properties").EnumerateObject().Select(x=>x.Name).OrderBy(x=>x));
    }
}

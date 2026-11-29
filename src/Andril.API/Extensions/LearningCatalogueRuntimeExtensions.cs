using Andril.Common.Accounts.Profiles;
using Andril.Learning.Entities;
using Andril.Learning.Interfaces;
using Andril.Learning.Services;
using Andril.API.Controllers.Learning;
using Andril.API.Authentication;
using Andril.Persistence.DbContexts;
using Andril.Persistence.Repositories.Learning;
using Andril.Shared.Authentication;

namespace Andril.API.Extensions;

public sealed record LearningCatalogueCategoryDto(Guid CategoryId,string Name);
public sealed record LearningCatalogueSkillDto(Guid SkillId,Guid CategoryId,string Name);
public sealed record LearningCatalogueResponse(string Revision,IReadOnlyList<LearningCatalogueCategoryDto> Categories,IReadOnlyList<LearningCatalogueSkillDto> Skills);

public static class LearningCatalogueRuntimeExtensions
{
    private sealed record Enabled;
    private sealed record HomeEnabled;
    private sealed record SetupEnabled;
    public static IServiceCollection AddVerifiedLearningSetup(this IServiceCollection services,IConfiguration configuration)
    {
        if(!configuration.GetValue<bool>("Learning:Setup:Enabled"))return services;
        var role=configuration["Learning:Setup:RuntimeRole"];
        if(string.IsNullOrWhiteSpace(role)||!configuration.GetValue<bool>("Learning:Catalogue:Enabled")||!configuration.GetValue<bool>("Learning:SetupRead:Enabled"))
            throw new InvalidOperationException("Learning Setup commands require restricted role, catalogue and persisted reads.");
        services.AddSingleton(new SetupEnabled());services.AddScoped<ILearningSetupMutationRepository>(sp=>LearningSetupPersistence.Create(
            sp.GetRequiredService<AccountsDbContext>(),sp.GetRequiredService<ICurrentUser>(),sp.GetRequiredService<IPrivateProfileService>(),role));
        services.AddScoped<ILearningSetupRepository>(sp=>sp.GetRequiredService<ILearningSetupMutationRepository>());
        services.AddScoped<ILearningSetupAccessBoundary>(sp=>LearningSetupPersistence.CreateAccess(
            sp.GetRequiredService<AccountsDbContext>(),sp.GetRequiredService<ICurrentUser>(),sp.GetRequiredService<IPrivateProfileService>(),role));
        services.AddScoped<LearningPreferencesApplicationService>();services.AddControlledLearningSetupOpenApi();return services;
    }
    public static WebApplication MapVerifiedLearningSetup(this WebApplication app)
    {
        if(app.Services.GetService<SetupEnabled>() is not null)app.MapLearningSetupCommands();return app;
    }
    public static IServiceCollection AddVerifiedLearningCatalogue(this IServiceCollection services,IConfiguration configuration)
    {
        if(!configuration.GetValue<bool>("Learning:Catalogue:Enabled"))return services;
        var role=configuration["Learning:Catalogue:RuntimeRole"];
        if(string.IsNullOrWhiteSpace(role))throw new InvalidOperationException("Learning catalogue requires a restricted runtime role.");
        services.AddSingleton(new Enabled());
        services.AddScoped<ILearningCataloguePublicationReader>(sp=>LearningCataloguePersistence.CreateReader(
            sp.GetRequiredService<AccountsDbContext>(),sp.GetRequiredService<ICurrentUser>(),sp.GetRequiredService<IPrivateProfileService>(),role));
        services.AddScoped<ILearningSkillCatalogueReader>(sp=>sp.GetRequiredService<ILearningCataloguePublicationReader>());
        return services;
    }
    public static IServiceCollection AddVerifiedLearningHome(this IServiceCollection services,IConfiguration configuration)
    {
        if(!configuration.GetValue<bool>("Learning:Home:Enabled"))return services;
        var role=configuration["Learning:Home:RuntimeRole"];
        if(string.IsNullOrWhiteSpace(role))throw new InvalidOperationException("Learning Home requires a restricted runtime role.");
        services.AddSingleton(new HomeEnabled());services.AddScoped<ILearningHomeReader>(sp=>LearningCataloguePersistence.CreateHomeReader(
            sp.GetRequiredService<AccountsDbContext>(),sp.GetRequiredService<ICurrentUser>(),sp.GetRequiredService<IPrivateProfileService>(),role));
        return services;
    }
    public static WebApplication MapVerifiedLearningHome(this WebApplication app)
    {
        if(app.Services.GetService<HomeEnabled>() is null)return app;
        app.MapGet("/api/learning/home",async(HttpContext http,ILearningHomeReader reader,CancellationToken ct)=> {
            http.Response.Headers.CacheControl="no-store";http.Response.Headers.Pragma="no-cache";
            try{
                var result=await reader.ReadAsync(ct);ct.ThrowIfCancellationRequested();
                return result.State==LearningSetupReadState.Available && result.Home is not null ? Results.Ok(result)
                    : Results.Problem(statusCode:result.State==LearningSetupReadState.Denied?403:503,title:"Learning Home unavailable.");
            }
            catch(OperationCanceledException) when(ct.IsCancellationRequested){throw;}
            catch(Exception){return Results.Problem(statusCode:503,title:"Learning Home unavailable.");}
        }).RequireAuthorization().WithMetadata(new ConfirmedIdentityRequired()).WithName("LearningHomePersistedRead").Produces<LearningHomeResult>().ProducesProblem(401).ProducesProblem(403).ProducesProblem(503);
        return app;
    }
    public static WebApplication MapVerifiedLearningCatalogue(this WebApplication app)
    {
        if(app.Services.GetService<Enabled>() is null)return app;
        app.MapGet("/api/v1/learning/catalogue/skills",async(HttpContext http,ILearningCataloguePublicationReader reader,CancellationToken ct)=> {
            http.Response.Headers.CacheControl="no-store";http.Response.Headers.Pragma="no-cache";
            try
            {
                var r=await reader.ReadPublicationAsync(ct);ct.ThrowIfCancellationRequested();
                if(r.Outcome!=LearningCatalogueOutcome.Available || r.Publication is null)
                    return Results.Problem(statusCode:r.Outcome==LearningCatalogueOutcome.Denied?403:503,title:"Learning catalogue unavailable.");
                var skills=r.Publication.Skills.Where(x=>x.Approved && x.Status==LearningSkillCatalogueStatus.Active).ToArray();
                return Results.Ok(new LearningCatalogueResponse(r.Publication.Revision.ToString("D"),
                    r.Publication.Categories.Where(x=>skills.Any(s=>s.CategoryId==x.Id)).Select(x=>new LearningCatalogueCategoryDto(x.Id,x.Name)).ToArray(),
                    skills.Select(x=>new LearningCatalogueSkillDto(x.Id,x.CategoryId,x.Name)).ToArray()));
            }
            catch(OperationCanceledException) when(ct.IsCancellationRequested){throw;}
            catch(Exception){return Results.Problem(statusCode:503,title:"Learning catalogue unavailable.");}
        }).RequireAuthorization().WithName("LearningCatalogueSkillsV1").Produces<LearningCatalogueResponse>().ProducesProblem(401).ProducesProblem(403).ProducesProblem(503);
        return app;
    }
}

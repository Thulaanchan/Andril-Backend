using Andril.API.Controllers.Learning;
using Andril.Common.Accounts.Profiles;
using Andril.Learning.Entities;
using Andril.Learning.Interfaces;
using Andril.Persistence.DbContexts;
using Andril.Persistence.Repositories.Learning;
using Andril.Shared.Authentication;

namespace Andril.API.Extensions;

public static class LearningSetupReadRuntimeExtensions
{
    private sealed record Enabled;
    public static IServiceCollection AddVerifiedLearningSetupRead(this IServiceCollection services,IConfiguration configuration)
    {
        if(!configuration.GetValue<bool>("Learning:SetupRead:Enabled"))return services;
        var role=configuration["Learning:SetupRead:RuntimeRole"];
        if(string.IsNullOrWhiteSpace(role))throw new InvalidOperationException("Learning setup reads require a restricted read-only runtime role.");
        services.AddSingleton(new Enabled());services.AddScoped<ILearningSetupSnapshotReader>(sp=>LearningSetupReadPersistence.Create(
            sp.GetRequiredService<AccountsDbContext>(),sp.GetRequiredService<ICurrentUser>(),sp.GetRequiredService<IPrivateProfileService>(),role));return services;
    }
    public static WebApplication MapVerifiedLearningSetupRead(this WebApplication app)
    {
        if(app.Services.GetService<Enabled>() is null)return app;
        app.MapGet(ControlledLearningSetupEndpoints.Root,async(HttpContext context,ILearningSetupSnapshotReader reader,CancellationToken ct)=>
        {
            context.Response.Headers.CacheControl="no-store";context.Response.Headers.Pragma="no-cache";
            try
            {
                var result=await reader.ReadAsync(ct);ct.ThrowIfCancellationRequested();
                if(result.State!=LearningSetupReadState.Available||result.Snapshot is null||!LearningSetupRevision.TryParse(result.StorageRevision,out _))
                    return Results.Problem(statusCode:result.State==LearningSetupReadState.Denied?403:503,title:"Learning setup read unavailable.");
                return Results.Ok(new LearningSetupResponse(result.StorageRevision!,
                    result.Snapshot.Selections.Where(s=>s.Kind==LearningSkillSelectionKind.Teaching).Select(s=>s.SkillId).ToArray(),
                    result.Snapshot.Selections.Where(s=>s.Kind==LearningSkillSelectionKind.Learning).Select(s=>s.SkillId).ToArray(),
                    result.Snapshot.Goals.Select(g=>new LearningGoalResponse(g.Id,g.Text)).ToArray()));
            }
            catch(OperationCanceledException)when(ct.IsCancellationRequested){throw;}
            catch(Exception){return Results.Problem(statusCode:503,title:"Learning setup read unavailable.");}
        }).RequireAuthorization().WithName("LearningSetupPersistedRead").Produces<LearningSetupResponse>().ProducesProblem(403).ProducesProblem(503);
        return app;
    }
}

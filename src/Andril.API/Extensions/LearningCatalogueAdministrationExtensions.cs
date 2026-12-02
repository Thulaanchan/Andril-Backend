using System.Text.Json.Serialization;
using Andril.API.Authentication;
using Andril.API.Authorization.Admin;
using Andril.API.Authorization.Learning;
using Andril.Common.Accounts.Onboarding;
using Andril.Learning.Entities;
using Andril.Learning.Interfaces;
using Andril.Persistence.DbContexts;
using Andril.Persistence.Repositories.Learning;
using Andril.Shared.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Andril.API.Extensions;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record LearningCatalogueCategoryInput(Guid CategoryId,string Name);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record LearningCatalogueSkillInput(Guid SkillId,Guid CategoryId,string Name,bool Approved,LearningSkillCatalogueStatus Status);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record LearningCataloguePublishRequest(Guid Revision,Guid? ExpectedRevision,string ApprovalReference,
    LearningCatalogueCategoryInput[] Categories,LearningCatalogueSkillInput[] Skills)
{
    public override string ToString()=>"Learning catalogue publication request [content omitted]";
}

/// <summary>Explicit publication transport only. Never installs a publisher, Product approval,
/// permission source or administrator grant. The existing publisher must hold current M6
/// authority and exact Product publication approval through its database commit.</summary>
public static class LearningCatalogueAdministrationExtensions
{
    public const string Route="/api/v1/admin/learning/catalogue/publications";
    private const string Policy="LearningCataloguePublication";
    private sealed record Enabled;

    public static IServiceCollection AddVerifiedLearningCatalogueDbCuration(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        if (!configuration.GetValue<bool>("Learning:CatalogueAdministration:Enabled") ||
            !configuration.GetValue<bool>("Learning:CatalogueAdministration:EnableDbPublisher"))
        {
            return services;
        }

        var permission = configuration["Learning:CatalogueAdministration:Permission"];
        if (string.IsNullOrWhiteSpace(permission))
            throw new InvalidOperationException("Learning catalogue DB curation requires Learning:CatalogueAdministration:Permission.");

        var connectionString = configuration.GetConnectionString("AndrilAccounts");
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new InvalidOperationException("Learning catalogue DB curation requires ConnectionStrings:AndrilAccounts.");

        services.TryAddScoped<ILearningCatalogueCurationAuthority>(sp =>
            new AdminPermissionBackedLearningCatalogueCurationAuthority(
                sp.GetRequiredService<ICurrentUser>(),
                sp.GetRequiredService<IOnboardingIdentity>(),
                sp.GetRequiredService<IAdminPermissionReader>(),
                permission,
                sp.GetService<IAdminCurrentMfaEvidenceReader>()));

        services.TryAddScoped<ILearningCataloguePublisher>(sp =>
        {
            var options = new DbContextOptionsBuilder<LearningCatalogueDbContext>()
                .UseNpgsql(connectionString, npgsql =>
                    npgsql.MigrationsHistoryTable("__EFMigrationsHistory_LearningCatalogue", "andril_learning"))
                .Options;
            return LearningCataloguePersistence.CreatePublisher(
                options,
                sp.GetRequiredService<ILearningCatalogueCurationAuthority>());
        });

        return services;
    }

    public static IServiceCollection AddVerifiedLearningCatalogueAdministration(this IServiceCollection services,IConfiguration configuration)
    {
        if(!configuration.GetValue<bool>("Learning:CatalogueAdministration:Enabled"))return services;
        var permission=configuration["Learning:CatalogueAdministration:Permission"];
        if(string.IsNullOrWhiteSpace(permission))throw new InvalidOperationException("An authoritative catalogue curation permission binding is required.");
        if(!services.Any(x=>x.ServiceType==typeof(ILearningCataloguePublisher))||
            !services.Any(x=>x.ServiceType==typeof(ILearningCatalogueCurationAuthority)))
            throw new InvalidOperationException("Catalogue curation requires explicitly supplied Product and M6 publication authority and publisher.");
        // A permission identifier configures a requirement, never a grant. Missing source denies.
        services.AddAdminModuleAuthorization();
        services.AddAuthorization(options=>options.AddPolicy(Policy,p=>p.RequireAuthenticatedUser()
            .AddRequirements(new AdminModulePermissionRequirement(permission,AdminModuleScope.Learning))));
        services.AddSingleton(new Enabled());
        services.AddOpenApi(options=>options.AddOperationTransformer((operation,context,_)=>{
            if(context.Description.RelativePath==Route.TrimStart('/')){
                operation.Parameters??=[];
                operation.Parameters.Add(new Microsoft.OpenApi.OpenApiParameter{Name="Idempotency-Key",In=Microsoft.OpenApi.ParameterLocation.Header,Required=true,
                    Description="Publication operation identity; never permission or approval. Do not automatically replay ambiguous outcomes.",
                    Schema=new Microsoft.OpenApi.OpenApiSchema{Type=Microsoft.OpenApi.JsonSchemaType.String,Format="uuid"}});
            }
            return Task.CompletedTask;
        }));
        return services;
    }

    public static WebApplication MapVerifiedLearningCatalogueAdministration(this WebApplication app)
    {
        if(app.Services.GetService<Enabled>() is null)return app;
        app.MapPost(Route,Publish).RequireAuthorization(Policy).WithMetadata(new ConfirmedIdentityRequired())
            .WithName("LearningCataloguePublicationV1").Accepts<LearningCataloguePublishRequest>("application/json")
            .Produces(204).ProducesProblem(400).ProducesProblem(401).ProducesProblem(403).ProducesProblem(409).ProducesProblem(503);
        return app;
    }

    private static async Task<IResult> Publish(HttpContext http,LearningCataloguePublishRequest request,CancellationToken ct)
    {
        http.Response.Headers.CacheControl="no-store";http.Response.Headers.Pragma="no-cache";
        try
        {
            var user=http.RequestServices.GetRequiredService<ICurrentUser>();
            var identity=http.RequestServices.GetRequiredService<IOnboardingIdentity>();
            if(!user.IsAuthenticated||user.UserId is not Guid subject||subject==Guid.Empty||!identity.IsConfirmedFor(subject))return Problem(403);
            if(!http.Request.Headers.TryGetValue("Idempotency-Key",out var header)||header.Count!=1||!Guid.TryParse(header[0],out var operation)||operation==Guid.Empty)
                return Problem(400);
            if(request.Categories is null||request.Skills is null||request.Categories.Any(x=>x is null)||request.Skills.Any(x=>x is null)||request.ExpectedRevision==Guid.Empty)
                return Problem(400);
            var publication=new LearningCataloguePublication(request.Revision,request.ApprovalReference,
                request.Categories.Select(x=>new LearningCatalogueCategory(x.CategoryId,x.Name)),
                request.Skills.Select(x=>new LearningCatalogueSkill(x.SkillId,x.CategoryId,x.Name,x.Approved,x.Status)));
            var publisher=http.RequestServices.GetService<ILearningCataloguePublisher>();
            if(publisher is null)return Problem(503);
            // Recheck current grant after binding. Publisher independently coordinates Product
            // approval, admin/MFA/lifecycle and revocation through commit, not this preflight.
            var authorization=http.RequestServices.GetRequiredService<IAuthorizationService>();
            if(!(await authorization.AuthorizeAsync(http.User,null,Policy)).Succeeded||!user.IsAuthenticated||user.UserId!=subject||!identity.IsConfirmedFor(subject))return Problem(403);
            var result=await publisher.PublishAsync(operation,request.ExpectedRevision,publication,ct);
            return result switch{
                LearningCatalogueOutcome.Available=>Results.NoContent(),
                LearningCatalogueOutcome.Denied=>Problem(403),
                LearningCatalogueOutcome.Conflict or LearningCatalogueOutcome.CommitUnknown=>Problem(409),
                _=>Problem(503)};
        }
        catch(OperationCanceledException)when(ct.IsCancellationRequested){throw;}
        catch(ArgumentException){return Problem(400);}
        catch(Exception){return Problem(503);}
    }
    private static IResult Problem(int status)=>Results.Problem(statusCode:status,title:"Learning catalogue publication unavailable.");
}

using System.Net;
using Andril.API.Authorization.Admin;
using Andril.API.Extensions;
using Microsoft.AspNetCore.Authorization;

if (args.Contains("--bootstrap-superadmin"))
{
    return SuperadminBootstrapTool.Execute(args);
}

var builder = WebApplication.CreateBuilder(args);
if (AppContext.TryGetSwitch("Andril.Testing.IsolateFromUserSecrets", out var isolateFromUserSecrets)
    && isolateFromUserSecrets)
{
    for (var i = builder.Configuration.Sources.Count - 1; i >= 0; i--)
    {
        if (builder.Configuration.Sources[i] is Microsoft.Extensions.Configuration.Json.JsonConfigurationSource json
            && string.Equals(json.Path, "secrets.json", StringComparison.OrdinalIgnoreCase))
        {
            builder.Configuration.Sources.RemoveAt(i);
        }
    }
}
if (builder.Environment.IsDevelopment() &&
    (builder.Configuration.GetValue<bool>("Andril:TeamIntegration:Enabled") || args.Contains("--team-integration")))
{
    builder.Configuration
        .AddJsonFile("appsettings.TeamIntegration.json", optional: false, reloadOnChange: false)
        .AddUserSecrets<Program>(optional: true)
        .AddEnvironmentVariables()
        .AddCommandLine(args);
}
builder.Services.AddControllers()
    .AddControlledSocialQuestionnaireResponses(builder.Configuration)
    .AddControlledSocialMatching(builder.Configuration)
    .AddControlledSharedGroups(builder.Configuration);
builder.Services.AddProblemDetails();
builder.Services.AddAndrilReadinessChecks(builder.Configuration);
builder.Services.AddSupabaseAuthentication(builder.Configuration, builder.Environment.IsDevelopment());
builder.Services.AddAccounts(builder.Configuration);
builder.Services.AddVerifiedSharedGroupsPersistence(builder.Configuration);
builder.Services.AddVerifiedLearningClassrooms(builder.Configuration);
builder.Services.AddVerifiedLearningPrivateCv(builder.Configuration);
builder.Services.AddVerifiedLearningPrivatePortfolios(builder.Configuration);
builder.Services.AddVerifiedLearningPrivateDiary(builder.Configuration);
builder.Services.AddVerifiedLearningOwnerActivities(builder.Configuration);
builder.Services.AddVerifiedLearningXpRead(builder.Configuration);
builder.Services.AddVerifiedLearningPublications(builder.Configuration);
builder.Services.AddVerifiedLearningProjectImports(builder.Configuration);
builder.Services.AddVerifiedLearningSetupRead(builder.Configuration);
builder.Services.AddVerifiedLearningCatalogueDbCuration(builder.Configuration);
builder.Services.AddVerifiedLearningCatalogue(builder.Configuration);
builder.Services.AddVerifiedLearningCatalogueAdministration(builder.Configuration);
builder.Services.AddVerifiedLearningHome(builder.Configuration);
builder.Services.AddVerifiedLearningSetup(builder.Configuration);
builder.Services.AddVerifiedLearningAiHistory(builder.Configuration);
builder.Services.AddVerifiedLearningAiRuntime(builder.Configuration);
builder.Services.AddVerifiedHobbiesGallery(builder.Configuration);
builder.Services.AddVerifiedHobbiesCommunity(builder.Configuration);
builder.Services.AddVerifiedHobbiesClubs(builder.Configuration);
builder.Services.AddVerifiedHobbiesMap(builder.Configuration);
builder.Services.AddVerifiedHobbiesFlightPoints(builder.Configuration);
builder.Services.AddVerifiedAdditionalProfilePhotos(builder.Configuration);
builder.Services.AddVerifiedAccountSessions(builder.Configuration);
builder.Services.AddVerifiedAccountLifecycle(builder.Configuration);
builder.Services.AddVerifiedAccountPrivacyAndLocations(builder.Configuration);
builder.Services.AddVerifiedEconomyRuntime(builder.Configuration, builder.Environment.IsDevelopment());
builder.Services.AddNotifications();
builder.Services.AddSupabaseIdentityVerification(builder.Configuration, builder.Environment.IsDevelopment());
builder.Services.AddSocialQuestionnaireServices();
builder.Services.AddModerationReportAuthorization();
builder.Services.AddDenyAllAdminAuthorization();
builder.Services.AddAdminModuleAuthorization();
builder.Services.AddVerifiedAdminRuntime(builder.Configuration, builder.Environment.IsDevelopment());
builder.Services.AddVerifiedAdminAiSafetyRuntime(builder.Configuration, builder.Environment.IsDevelopment());
builder.Services.AddVerifiedSocialAbuseReportingRuntime(builder.Configuration);
builder.Services.AddVerifiedSocialContextualAiRuntime(builder.Configuration);
builder.Services.AddVerifiedCommunicationChatRuntime(builder.Configuration);
builder.Services.AddVerifiedNotificationsRuntime(builder.Configuration);
builder.Services.AddVerifiedModerationCaseRuntime(builder.Configuration);
builder.Services.AddTrustedProviderSessionSynchronization(builder.Configuration);

if (builder.Environment.IsDevelopment())
{
    builder.Services.AddM2RuntimeOpenApi();
    builder.Services.AddMainApplicationWalletRead(builder.Configuration, builder.Environment.IsDevelopment());
    builder.Services.AddControlledQaCombinedHost(builder.Configuration, builder.Environment.IsDevelopment());
}

var allowedOrigins = RestrictedCorsConfiguration.ReadAllowedOrigins(
    builder.Configuration, builder.Environment.IsDevelopment());
if (allowedOrigins.Length > 0)
{
    builder.Services.AddCors(options =>
    {
        options.AddPolicy("AndrilTeamCors", policy =>
        {
            policy.WithOrigins(allowedOrigins)
                .AllowAnyHeader()
                .AllowAnyMethod()
                .AllowCredentials();
        });
    });
}

var app = builder.Build();
app.UseExceptionHandler();
// Apply even to authentication challenges, redirects and model-binding failures.
app.Use(async (context, next) =>
{
    if (Andril.API.Authentication.IdentityProtectedRoutes.Contains(context))
        context.Response.OnStarting(() =>
        {
            if (!context.Response.Headers.CacheControl.ToString().Equals("private, no-store", StringComparison.Ordinal))
                context.Response.Headers.CacheControl = "no-store";
            return Task.CompletedTask;
        });
    await next(context);
});
app.UseHttpsRedirection();
if (app.Environment.IsDevelopment())
{
    app.Use(async (context, next) =>
    {
        var path = context.Request.Path;
        if ((path.StartsWithSegments("/swagger") || path.StartsWithSegments("/openapi"))
            && (context.Connection.LocalIpAddress is not { } local || !IPAddress.IsLoopback(local)
                || context.Connection.RemoteIpAddress is not { } remote || !IPAddress.IsLoopback(remote)
                || !string.Equals(context.Request.Host.Host, "localhost", StringComparison.OrdinalIgnoreCase)))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        await next(context);
    });

    app.MapOpenApi().AllowAnonymous();
    app.MapDevelopmentContractReference();
}

app.UseAuthentication();
if (allowedOrigins.Length > 0)
{
    app.UseCors("AndrilTeamCors");
}
app.UseRateLimiter();
app.UseMiddleware<Andril.API.Middleware.ConfirmedAccountIdentityMiddleware>();
app.UseAuthorization();
app.MapControllers();
app.MapTeamIntegrationPolicyDocuments();
// The full economy runtime owns the wallet route when enabled. Register the
// standalone Development wallet only when neither full composition owns it.
if (!ControlledQaCombinedHostExtensions.IsCombinedHostEnabled(app.Configuration, app.Environment.IsDevelopment())
    && !app.Configuration.GetValue<bool>("Economy:Runtime:Enabled"))
{
    app.MapEligibleMainApplicationWalletRead();
}
app.MapControlledQaCombinedHost();
app.MapVerifiedLearningClassrooms();
app.MapVerifiedLearningPrivateCv();
app.MapVerifiedLearningPrivatePortfolios();
app.MapVerifiedLearningPrivateDiary();
app.MapVerifiedLearningOwnerActivities();
app.MapVerifiedLearningXpRead();
app.MapVerifiedLearningPublications();
app.MapVerifiedLearningProjectImports();
app.MapVerifiedLearningSetupRead();
app.MapVerifiedLearningCatalogue();
app.MapVerifiedLearningCatalogueAdministration();
app.MapVerifiedLearningHome();
app.MapVerifiedLearningSetup();
app.MapVerifiedLearningAiHistory();
app.MapVerifiedLearningAiRuntime();
app.MapVerifiedHobbiesGallery();
app.MapVerifiedHobbiesCommunity();
app.MapVerifiedHobbiesMap();
app.MapVerifiedHobbiesFlightPoints();
app.MapVerifiedAdditionalProfilePhotos();
app.MapVerifiedAccountSessions();
app.MapTrustedProviderSessionSynchronization();
app.MapVerifiedAccountLifecycle();
app.MapVerifiedAccountPrivacyAndLocations();
app.MapVerifiedEconomyRuntime();
app.MapVerifiedSocialAbuseReportingRuntime();
app.MapVerifiedSocialContextualAiRuntime();
app.MapVerifiedCommunicationChatRuntime();
app.MapVerifiedNotificationsRuntime();
app.MapVerifiedModerationCaseRuntime();
app.MapVerifiedAdminRuntime();
app.MapVerifiedAdminAiSafetyRuntime();
app.MapGet("/health", () => Results.Ok(new { status = "ok" }))
   .WithName("HealthCheck")
   .AllowAnonymous();
app.MapAndrilReadinessChecks();
app.Run();
return 0;

public partial class Program { }

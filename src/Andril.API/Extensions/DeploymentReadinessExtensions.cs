using Andril.API.Authentication;
using Andril.API.Integrations.AI;
using Andril.API.Integrations.Payments;
using Andril.API.Integrations.RTC;
using Andril.API.Integrations.Storage;
using Andril.Hobbies.Map.Contributions;
using Npgsql;

namespace Andril.API.Extensions;

public static class DeploymentReadinessExtensions
{
    public static IServiceCollection AddAndrilReadinessChecks(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddHealthChecks();
        return services;
    }

    public static WebApplication MapAndrilReadinessChecks(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);

        app.MapGet("/health/ready", async (HttpContext httpContext, IConfiguration configuration, IHostEnvironment environment, CancellationToken cancellationToken) =>
        {
            var checks = new Dictionary<string, object>(StringComparer.Ordinal);
            var ready = true;

            var connectionString = configuration.GetConnectionString("AndrilAccounts");
            if (string.IsNullOrWhiteSpace(connectionString))
            {
                ready = false;
                checks["accountsDatabase"] = new { status = "unconfigured" };
            }
            else
            {
                try
                {
                    await using var connection = new NpgsqlConnection(connectionString);
                    await connection.OpenAsync(cancellationToken);
                    await using var command = connection.CreateCommand();
                    command.CommandText = "SELECT 1";
                    command.CommandTimeout = 3;
                    await command.ExecuteScalarAsync(cancellationToken);
                    checks["accountsDatabase"] = new { status = "ready" };
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch
                {
                    ready = false;
                    checks["accountsDatabase"] = new { status = "unavailable" };
                }
            }

            var authOptions = new SupabaseAuthOptions();
            configuration.GetSection("SupabaseAuth").Bind(authOptions);
            var authConfigured = authOptions.TryGetIssuer(out _, environment.IsDevelopment());
            if (!authConfigured)
                ready = false;
            checks["supabaseAuth"] = new { status = authConfigured ? "configured" : "unconfigured" };

            var sessionsEnabled = configuration.GetValue<bool>("AccountSessions:Enabled");
            var sessionWriterConfigured = !string.IsNullOrWhiteSpace(
                configuration["AccountSessions:WriterConnectionString"]
                ?? configuration.GetConnectionString("FinancialSessionAuthorityWriter"));
            var revisionReaderConfigured = !string.IsNullOrWhiteSpace(
                configuration["AccountSessions:RevisionReaderConnectionString"]
                ?? configuration.GetConnectionString("FinancialSessionRevisionReader"));
            var providerSessionConfigured = PostgresProviderCurrentSessionReader.IsConfigured(
                configuration, environment.IsDevelopment());
            var sessionsConfigured = sessionWriterConfigured && revisionReaderConfigured && providerSessionConfigured;
            if (sessionsEnabled && !sessionsConfigured)
                ready = false;
            checks["accountSessions"] = new
            {
                status = !sessionsEnabled ? "disabled" : sessionsConfigured ? "configured" : "unconfigured"
            };

            var pspReport = PaymentProviderReadinessInspector.Inspect(configuration);
            checks["payments"] = new
            {
                status = pspReport.AnyProviderReady ? "configured" : "fail_closed_unconfigured",
                providers = pspReport.Providers.Select(p => new { p.Provider, p.ReadinessState })
            };

            var storageReport = StorageReadinessInspector.Inspect(configuration);
            var mapVerifierPresent = httpContext.RequestServices.GetService<IMapCaptureStatementVerifier>() is not null;
            var photoProcessorApproved = httpContext.RequestServices
                .GetService<Andril.Common.Accounts.Profiles.IProfileImageInspector>()?.IsApprovedAndConfigured == true;
            checks["storage"] = new
            {
                status = storageReport.AllEnabledReady ? "ready_or_fail_closed" : "attention_required",
                profilePhotoProcessor = photoProcessorApproved ? "approved_configured" : "fail_closed_unconfigured",
                mapCaptureAttestation = mapVerifierPresent ? "configured" : "fail_closed_unconfigured",
                buckets = storageReport.Buckets.Select(b => new { b.BucketName, b.Enabled, b.ReadinessState, b.BlockingReason })
            };

            var callingReport = LiveKitReadinessInspector.Inspect(configuration);
            checks["communication"] = new
            {
                liveKitCalling = new
                {
                    callingReport.Enabled,
                    callingReport.Configured,
                    callingReport.ReadinessState,
                    callingReport.BlockingReason
                }
            };

            var aiReport = AiProviderReadinessInspector.Inspect(configuration);
            checks["ai"] = new
            {
                provider = aiReport.Provider,
                aiReport.Enabled,
                aiReport.Configured,
                aiReport.LearningRuntimeEnabled,
                aiReport.SocialContextualRuntimeEnabled,
                aiReport.ReadinessState,
                aiReport.BlockingReason
            };

            var payload = new
            {
                status = ready ? "ready" : "unready",
                checks
            };

            return ready
                ? Results.Ok(payload)
                : Results.Json(payload, statusCode: StatusCodes.Status503ServiceUnavailable);
        })
            .WithName("ReadinessCheck")
            .WithTags("System")
            .WithSummary("Inspect backend dependency readiness")
            .WithDescription("Reports core readiness and separate provider configuration states. A 200 response does not prove every feature or external provider is operational.")
            .Produces(200)
            .Produces(503)
            .AllowAnonymous();

        return app;
    }
}

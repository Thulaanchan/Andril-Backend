using Andril.API.Authentication;
using Andril.API.Integrations.Payments;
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

        app.MapGet("/health/ready", async (IConfiguration configuration, IHostEnvironment environment, CancellationToken cancellationToken) =>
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

            var pspReport = PaymentProviderReadinessInspector.Inspect(configuration);
            checks["payments"] = new
            {
                status = pspReport.AnyProviderReady ? "configured" : "fail_closed_unconfigured",
                providers = pspReport.Providers.Select(p => new { p.Provider, p.ReadinessState })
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
            .AllowAnonymous()
            .ExcludeFromDescription();

        return app;
    }
}

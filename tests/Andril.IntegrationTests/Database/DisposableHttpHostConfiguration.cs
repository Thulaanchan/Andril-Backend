using System.Text.RegularExpressions;
using Andril.API.Authentication;
using Andril.Persistence.Repositories.Economy.Authority;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Hosting;

namespace Andril.IntegrationTests.Database;

/// <summary>
/// Keeps full <see cref="Program"/> HTTP fixtures isolated from developer UserSecrets
/// (Communication chat, provider-session readers) without weakening production code.
/// </summary>
internal static partial class DisposableHttpHostConfiguration
{
    /// <summary>Development is required for OpenAPI inventory tests; disposable config blocks team UserSecrets reload.</summary>
    internal const string DefaultHostEnvironment = "Development";
    [GeneratedRegex(@"^(postgres|andril_(m2_test|social_test|m2_qa)_[0-9a-f]{32})$", RegexOptions.CultureInvariant)]
    private static partial Regex DisposableDatabaseName();

    internal static void ApplyCommunicationDisabled(IDictionary<string, string?> settings)
    {
        SetIfMissing(settings, "SupabaseAuth:ProjectUrl", "https://fixture.invalid.supabase.co");
        SetIfMissing(settings, "SupabaseAuth:Audience", "authenticated");
        SetIfMissing(settings, "SupabaseAuth:SigningAlgorithm", "ES256");
        SetIfMissing(settings, "SupabaseIdentity:PublishableKey", "sb_publishable_disposable_fixture");
        settings["Andril:TeamIntegration:Enabled"] = "false";
        settings["ConnectionStrings:AndrilAccountsGrantIssuer"] = string.Empty;
        settings["Communication:Chat:Enabled"] = "false";
        settings["Communication:Chat:RealtimeEnabled"] = "false";
        settings["Communication:Calling:Enabled"] = "false";
        settings["Communication:LiveStreaming:Enabled"] = "false";
        settings["Communication:Chat:Attachments:CleanupWorker:Enabled"] = "false";
    }

    internal static void PreferDisposableConfiguration(IHostBuilder builder, IDictionary<string, string?> settings) =>
        PreferDisposableConfigurationCore(settings, host => ApplyHostBuilderConfiguration(host, settings), builder);

    internal static void PreferDisposableConfiguration(IWebHostBuilder builder, IDictionary<string, string?> settings) =>
        PreferDisposableConfigurationCore(settings, host => ApplyWebHostBuilderConfiguration(host, settings), builder);

    private static void PreferDisposableConfigurationCore<TBuilder>(
        IDictionary<string, string?> settings,
        Action<TBuilder> configure,
        TBuilder builder)
    {
        AppContext.SetSwitch("Andril.Testing.IsolateFromUserSecrets", true);
        ApplyCommunicationDisabled(settings);
        configure(builder);
    }

    private static void ApplyHostBuilderConfiguration(IHostBuilder builder, IDictionary<string, string?> settings)
    {
        var frozen = new Dictionary<string, string?>(settings)
        {
            ["Andril:TeamIntegration:Enabled"] = "false"
        };
        builder.ConfigureAppConfiguration((_, config) => AppendDisposableConfiguration(config, frozen));
    }

    private static void ApplyWebHostBuilderConfiguration(IWebHostBuilder builder, IDictionary<string, string?> settings)
    {
        var frozen = new Dictionary<string, string?>(settings);
        foreach (var (key, value) in frozen)
        {
            if (value is not null)
                builder.UseSetting(key, value);
        }

        builder.UseSetting("Andril:TeamIntegration:Enabled", "false");
        builder.ConfigureAppConfiguration((_, config) => AppendDisposableConfiguration(config, frozen));
    }

    private static void AppendDisposableConfiguration(IConfigurationBuilder config, IReadOnlyDictionary<string, string?> frozen)
    {
        for (var i = config.Sources.Count - 1; i >= 0; i--)
        {
            if (config.Sources[i] is Microsoft.Extensions.Configuration.Json.JsonConfigurationSource json
                && string.Equals(json.Path, "secrets.json", StringComparison.OrdinalIgnoreCase))
            {
                config.Sources.RemoveAt(i);
            }
        }

        config.AddInMemoryCollection(frozen);
    }

    internal static void RegisterConfirmedIdentityHttpFixtures(IServiceCollection services)
    {
        services.RemoveAll<IProviderCurrentSessionReader>();
        services.AddSingleton<IProviderCurrentSessionReader, FixtureProviderCurrentSessionReader>();
        services.RemoveAll<IOwnedSessionStatusReader>();
        services.AddSingleton<IOwnedSessionStatusReader, FixtureOwnedSessionActiveReader>();
    }

    internal static Guid StableSessionId(Guid subject)
    {
        Span<byte> bytes = stackalloc byte[16];
        subject.TryWriteBytes(bytes);
        return new Guid(bytes);
    }

    internal static void AssertDisposableAuthSessionsTarget(string connectionString)
    {
        var builder = new Npgsql.NpgsqlConnectionStringBuilder(connectionString);
        var host = builder.Host ?? string.Empty;
        var isLoopback = host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || host.Equals("127.0.0.1", StringComparison.Ordinal)
            || host.Equals("::1", StringComparison.Ordinal);
        if (!isLoopback)
            throw new InvalidOperationException("Auth session stubs are only permitted on loopback disposable databases.");

        var database = builder.Database ?? string.Empty;
        if (!DisposableDatabaseName().IsMatch(database))
            throw new InvalidOperationException(
                "Auth session stubs are only permitted on disposable test database names.");
    }

    private sealed class FixtureProviderCurrentSessionReader : IProviderCurrentSessionReader
    {
        public Task<ProviderCurrentSession> ReadAsync(Guid subject, Guid session, CancellationToken token) =>
            Task.FromResult(new ProviderCurrentSession(subject, session, true, null, "disposable-http-fixture"));
    }

    private sealed class FixtureOwnedSessionActiveReader : IOwnedSessionStatusReader
    {
        public Task<bool?> ReadActiveAsync(Guid subject, Guid sessionId, CancellationToken cancellationToken) =>
            Task.FromResult<bool?>(true);
    }

    private static void SetIfMissing(IDictionary<string, string?> settings, string key, string value)
    {
        if (!settings.ContainsKey(key) || string.IsNullOrWhiteSpace(settings[key]))
            settings[key] = value;
    }

    internal static void ConfigureFixtureAuthenticationDefaults(IServiceCollection services, string scheme)
    {
        services.Configure<Microsoft.AspNetCore.Authentication.AuthenticationOptions>(options =>
        {
            options.DefaultAuthenticateScheme = scheme;
            options.DefaultChallengeScheme = scheme;
            options.DefaultForbidScheme = scheme;
        });
    }
}
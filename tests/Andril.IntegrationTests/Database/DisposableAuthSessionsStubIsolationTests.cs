using Andril.Persistence.Deployment;
using Xunit;

namespace Andril.IntegrationTests.Database;

public sealed class DisposableAuthSessionsStubIsolationTests
{
    [Fact]
    public async Task EnsureDisposableAuthSessionsStub_RejectsRemoteHost()
    {
        const string remote =
            "Host=db.supabase.co;Database=andril_social_test_0123456789abcdef0123456789abcdef;Username=postgres;Password=x;SslMode=VerifyFull";
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            DatabaseDeploymentPlan.EnsureDisposableAuthSessionsStubAsync(remote));
    }

    [Fact]
    public async Task EnsureDisposableAuthSessionsStub_RejectsLoopbackNonDisposableDatabaseName()
    {
        const string hostedName =
            "Host=127.0.0.1;Database=andril_production;Username=postgres;Password=x";
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            DatabaseDeploymentPlan.EnsureDisposableAuthSessionsStubAsync(hostedName));
    }

    [Fact]
    public void AssertDisposableAuthSessionsTarget_AcceptsCanonicalM2Name()
    {
        DisposableHttpHostConfiguration.AssertDisposableAuthSessionsTarget(
            "Host=127.0.0.1;Database=andril_m2_test_0123456789abcdef0123456789abcdef;Username=postgres");
    }
}
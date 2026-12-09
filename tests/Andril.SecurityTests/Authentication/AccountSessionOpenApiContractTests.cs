using Xunit;

namespace Andril.SecurityTests.Authentication;

public sealed class AccountSessionOpenApiContractTests
{
    [Fact]
    public void PublishedSessionContractDocumentsAuthorityRevisionAndCompareAndSwap()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName,
            "contracts", "openapi", "andril-api.v1.yaml")))
            directory = directory.Parent;
        Assert.NotNull(directory);
        var contract = File.ReadAllText(Path.Combine(directory.FullName,
            "contracts", "openapi", "andril-api.v1.yaml"));
        var schemas = contract.Split("    CurrentAccountSession:")[1].Split("    AccountProblem:")[0];
        Assert.Contains("required: [sessionId, valid, validUntilUtc, checkpoint, revision]", schemas);
        Assert.Contains("revision: { type: integer, format: int64, minimum: 1 }", schemas);
        Assert.Contains("required: [expectedRevision]", schemas);
        Assert.Contains("expectedRevision: { type: integer, format: int64, minimum: 0 }", schemas);

        var routes = contract.Split("  /api/v1/account/sessions/current:")[1]
            .Split("  /api/v1/account/modules/status:")[0];
        Assert.Contains("#/components/schemas/CurrentAccountSession", routes);
        Assert.Contains("#/components/schemas/RevokeAccountSessionRequest", routes);
        Assert.Contains("#/components/schemas/RevokeAccountSessionResult", routes);
        Assert.Contains("name: Idempotency-Key", routes);
        Assert.Contains("'400':", routes);
        Assert.Contains("'409':", routes);
        Assert.Contains("'503':", routes);
    }
}

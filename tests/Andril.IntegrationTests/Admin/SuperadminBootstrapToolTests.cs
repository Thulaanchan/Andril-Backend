using System;
using Andril.API.Authorization.Admin;
using Xunit;

namespace Andril.IntegrationTests.Admin;

public sealed class SuperadminBootstrapToolTests
{
    [Fact]
    public void Execute_WithoutMasterSecret_ReturnsErrorCode()
    {
        Environment.SetEnvironmentVariable(SuperadminBootstrapTool.MasterSecretEnvVar, null);
        var exitCode = SuperadminBootstrapTool.Execute(["--bootstrap-superadmin"]);
        Assert.Equal(1, exitCode);
    }

    [Fact]
    public void Execute_WithShortSecret_ReturnsErrorCode()
    {
        Environment.SetEnvironmentVariable(SuperadminBootstrapTool.MasterSecretEnvVar, "too_short_secret");
        try
        {
            var exitCode = SuperadminBootstrapTool.Execute(["--bootstrap-superadmin"]);
            Assert.Equal(1, exitCode);
        }
        finally
        {
            Environment.SetEnvironmentVariable(SuperadminBootstrapTool.MasterSecretEnvVar, null);
        }
    }

    [Fact]
    public void Execute_WithValidSecret_ReturnsSuccess()
    {
        var validSecret = new string('x', 36);
        Environment.SetEnvironmentVariable(SuperadminBootstrapTool.MasterSecretEnvVar, validSecret);
        try
        {
            var exitCode = SuperadminBootstrapTool.Execute(["--bootstrap-superadmin"]);
            Assert.Equal(0, exitCode);
        }
        finally
        {
            Environment.SetEnvironmentVariable(SuperadminBootstrapTool.MasterSecretEnvVar, null);
        }
    }
}

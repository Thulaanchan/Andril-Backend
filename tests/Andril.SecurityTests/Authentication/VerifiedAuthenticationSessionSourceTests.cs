using System.Security.Claims;
using Andril.API.Authentication;
using Andril.Common.Accounts;
using Andril.Persistence.DbContexts;
using Andril.Persistence.Repositories.Economy.Authority;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Andril.SecurityTests.Authentication;

public sealed class VerifiedAuthenticationSessionSourceTests
{
    [Theory]
    [InlineData("missing-confirmation")][InlineData("foreign-confirmation")][InlineData("anonymous")]
    [InlineData("duplicate-subject")][InlineData("duplicate-session")][InlineData("missing-exp")]
    [InlineData("duplicate-exp")][InlineData("expired")][InlineData("infinite-exp")]
    [InlineData("foreign-issuer")][InlineData("missing-issuer")][InlineData("duplicate-issuer")]
    [InlineData("empty-session")][InlineData("unauthenticated")]
    [InlineData("foreign-audience")][InlineData("missing-audience")][InlineData("duplicate-audience")]
    public async Task ClientClaimsWithoutCanonicalEvidenceNeverReachAccountOrProvider(string defect)
    {
        var id = Guid.NewGuid();
        const string issuer = "https://source-test.supabase.co/auth/v1";
        var claims = new List<Claim>
        {
            new("sub",id.ToString()),new("role","authenticated"),new("is_anonymous","false"),
            new("session_id",Guid.NewGuid().ToString()),new("exp",DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeSeconds().ToString()),
            new("iss",issuer),new("aud","authenticated")
        };
        void Replace(string type, string value) { claims.RemoveAll(x=>x.Type==type); claims.Add(new(type,value)); }
        switch (defect)
        {
            case "anonymous": Replace("is_anonymous","true"); break;
            case "duplicate-subject": claims.Add(new("sub",Guid.NewGuid().ToString())); break;
            case "duplicate-session": claims.Add(new("session_id",Guid.NewGuid().ToString())); break;
            case "empty-session": Replace("session_id",Guid.Empty.ToString()); break;
            case "missing-exp": claims.RemoveAll(x=>x.Type=="exp"); break;
            case "duplicate-exp": claims.Add(new("exp",DateTimeOffset.UtcNow.AddMinutes(20).ToUnixTimeSeconds().ToString())); break;
            case "expired": Replace("exp","1"); break;
            case "infinite-exp": Replace("exp",long.MaxValue.ToString()); break;
            case "foreign-issuer": Replace("iss","https://foreign.supabase.co/auth/v1"); break;
            case "missing-issuer": claims.RemoveAll(x=>x.Type=="iss"); break;
            case "duplicate-issuer": claims.Add(new("iss",issuer)); break;
            case "foreign-audience": Replace("aud","foreign"); break;
            case "missing-audience": claims.RemoveAll(x=>x.Type=="aud"); break;
            case "duplicate-audience": claims.Add(new("aud","authenticated")); break;
        }
        var context = new DefaultHttpContext
        { User = new(new ClaimsIdentity(claims, defect == "unauthenticated" ? null : "Bearer")) };
        if (defect != "missing-confirmation")
            context.Features.Set(new ConfirmedIdentityFeature(defect == "foreign-confirmation" ? Guid.NewGuid() : id));
        var http = new HttpContextAccessor { HttpContext = context };
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>
        {
            ["SupabaseAuth:ProjectUrl"]="https://source-test.supabase.co",
            ["SupabaseAuth:SigningAlgorithm"]="ES256"
        }).Build();
        await using var db = new AccountsDbContext(new DbContextOptions<AccountsDbContext>());
        var accounts = new Accounts(); var provider = new Provider();
        var source = new VerifiedAuthenticationSessionSource(new HttpCurrentUser(http),new OnboardingIdentity(http),
            http,accounts,db,provider,config,TimeProvider.System);
        Assert.Null(await source.ReadAsync(default));
        Assert.Equal(0,accounts.Calls); Assert.Equal(0,provider.Calls);
    }

    private sealed class Accounts : IAccountRepository
    {
        internal int Calls;
        public Task<Account?> FindBySubjectAsync(Guid subject,CancellationToken ct) { Calls++; throw new InvalidOperationException("Unexpected account access"); }
        public Task<Account> GetOrCreateAsync(Guid subject,DateTimeOffset now,CancellationToken ct) => throw new InvalidOperationException("Must not initialize account");
    }
    private sealed class Provider : IProviderCurrentSessionReader
    {
        internal int Calls;
        public Task<ProviderCurrentSession> ReadAsync(Guid subject,Guid session,CancellationToken ct)
        { Calls++; throw new InvalidOperationException("Unexpected provider access"); }
    }
}

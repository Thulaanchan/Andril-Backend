using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Andril.Persistence.DbContexts;

// Same offline-only design-time boundary as the existing Accounts/Economy
// factories. Operators generate/review SQL; this never opens a hosted database.
public sealed class FinancialAuthorityDbContextFactory : IDesignTimeDbContextFactory<FinancialAuthorityDbContext>
{
    public FinancialAuthorityDbContext CreateDbContext(string[] args)=>new(new DbContextOptionsBuilder<FinancialAuthorityDbContext>()
        .UseNpgsql("Host=127.0.0.1;Database=andril_model_only;Username=unused",p=>
            p.MigrationsHistoryTable(FinancialAuthorityDbContext.History,FinancialAuthorityDbContext.Schema))
        .AddInterceptors(new OfflineConnectionGuard()).Options);

    private sealed class OfflineConnectionGuard:DbConnectionInterceptor
    {
        public override InterceptionResult ConnectionOpening(DbConnection connection,ConnectionEventData eventData,InterceptionResult result)
            =>throw new InvalidOperationException("Authority design-time context supports offline operations only.");
        public override ValueTask<InterceptionResult> ConnectionOpeningAsync(DbConnection connection,ConnectionEventData eventData,
            InterceptionResult result,CancellationToken cancellationToken=default)
            =>throw new InvalidOperationException("Authority design-time context supports offline operations only.");
    }
}

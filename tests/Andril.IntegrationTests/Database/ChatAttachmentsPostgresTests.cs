using Andril.Persistence.Deployment;
using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace Andril.IntegrationTests.Database;

public sealed class ChatAttachmentsPostgresTests
{
    [LocalPostgresFact]
    public async Task AttachmentMigrations_InstallRestrictedOperationsAndRollbackReapplyCleanly()
    {
        await using var fixture = await WorkstreamBRestrictedRolePostgresTests.RestrictedFixture.CreateAsync();
        var installSql = await File.ReadAllTextAsync(
            Path.Combine(AppContext.BaseDirectory, "install-canonical-entitlements.sql"));
        var deployed = await DatabaseDeploymentPlan.DeployAllAsync(fixture.OwnerConnection, installSql);
        Assert.True(deployed.CanonicalEntitlementsInstalled);

        var chatTrack = DatabaseDeploymentPlan.OrderedTracks.Single(
            track => track.ContextType == typeof(MessagingStoreDbContext));
        await using var connection = new Npgsql.NpgsqlConnection(fixture.OwnerConnection);
        await using var db = chatTrack.CreateDbContext(connection);
        var functions = new[]
        {
            "andril_chat.initiate_chat_attachment(uuid,varchar,uuid,uuid,uuid,uuid,text,varchar,varchar,varchar,timestamptz,timestamptz)",
            "andril_chat.mark_chat_attachment_quarantined(uuid,varchar,uuid,uuid,uuid,timestamptz)",
            "andril_chat.complete_chat_attachment(uuid,varchar,uuid,uuid,uuid,varchar,bigint,text,varchar,timestamptz,timestamptz)",
            "andril_chat.read_chat_attachment(uuid,varchar,uuid,uuid,uuid)",
            "andril_chat.associate_chat_attachment(uuid,varchar,uuid,uuid,uuid,uuid,timestamptz)",
            "andril_chat.record_live_stream_webhook_event(varchar,varchar,varchar,varchar,varchar,timestamptz)",
            "andril_chat.claim_due_live_stream_cleanup(integer,timestamptz)",
            "andril_chat.complete_live_stream_cleanup(uuid,boolean,timestamptz)",
            "andril_chat.claim_due_chat_attachment_cleanup(integer,timestamptz)",
            "andril_chat.complete_chat_attachment_cleanup(uuid,boolean,timestamptz)",
            "andril_chat.reset_chat_attachment_cleanup_on_retry()"
        };
        foreach (var function in functions)
        {
            Assert.True(await fixture.ScalarAsync<bool>(fixture.OwnerConnection,
                $"SELECT to_regprocedure('{function}') IS NOT NULL"));
            Assert.False(await fixture.ScalarAsync<bool>(fixture.OwnerConnection,
                $"SELECT has_function_privilege('public','{function}','EXECUTE')"));
        }
        Assert.True(await fixture.ScalarAsync<bool>(fixture.OwnerConnection, """
            SELECT bool_and(relrowsecurity AND relforcerowsecurity)
            FROM pg_catalog.pg_class
            WHERE oid IN ('andril_chat.chat_attachments'::regclass,
                          'andril_chat.message_attachments'::regclass)
            """));
        Assert.True(await fixture.ScalarAsync<bool>(fixture.OwnerConnection, """
            SELECT EXISTS(SELECT 1 FROM pg_catalog.pg_constraint
                WHERE conrelid='andril_chat.operation_grants'::regclass
                  AND conname='operation_grants_operation_check'
                  AND pg_get_constraintdef(oid) LIKE '%initiate_attachment%')
            """));

        await db.GetService<IMigrator>().MigrateAsync("20261209030000_MessagingLiveStreamingSessions");
        foreach (var function in functions.Skip(5))
            Assert.False(await fixture.ScalarAsync<bool>(fixture.OwnerConnection,
                $"SELECT to_regprocedure('{function}') IS NOT NULL"));
        Assert.False(await fixture.ScalarAsync<bool>(fixture.OwnerConnection,
            "SELECT to_regclass('andril_chat.chat_attachments') IS NOT NULL"));
        Assert.False(await fixture.ScalarAsync<bool>(fixture.OwnerConnection, """
            SELECT EXISTS(SELECT 1 FROM pg_catalog.pg_constraint
                WHERE conrelid='andril_chat.operation_grants'::regclass
                  AND conname='operation_grants_operation_check'
                  AND pg_get_constraintdef(oid) LIKE '%initiate_attachment%')
            """));

        await db.Database.MigrateAsync();
        Assert.True(await fixture.ScalarAsync<bool>(fixture.OwnerConnection,
            "SELECT to_regclass('andril_chat.chat_attachments') IS NOT NULL"));
        Assert.True(await fixture.ScalarAsync<bool>(fixture.OwnerConnection,
            $"SELECT to_regprocedure('{functions[2]}') IS NOT NULL"));
    }
}

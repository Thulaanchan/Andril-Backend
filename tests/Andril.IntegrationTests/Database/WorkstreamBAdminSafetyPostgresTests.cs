using Andril.AI.ChatBox;
using Andril.AI.DTOs;
using Andril.AI.Interfaces;
using Andril.Persistence.DbContexts;
using Andril.Persistence.Repositories.Moderation;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Xunit;

namespace Andril.IntegrationTests.Database;

public sealed class WorkstreamBAdminSafetyPostgresTests
{
    [LocalPostgresFact]
    public async Task Ad15Migration_UpDownUp_RestoresLegacyDecisionFunction()
    {
        await using var store = await SocialLifecycleDatabase.CreateAsync();
        var connection = store.Database.ConnectionString;
        await using (var accounts = new AccountsDbContext(new DbContextOptionsBuilder<AccountsDbContext>()
            .UseNpgsql(connection, p => p.MigrationsHistoryTable("__EFMigrationsHistory", "andril_identity")).Options))
            await accounts.Database.MigrateAsync();
        await using (var economy = new EconomyDbContext(new DbContextOptionsBuilder<EconomyDbContext>()
            .UseNpgsql(connection, p => p.MigrationsHistoryTable("__EFMigrationsHistory_Economy", "andril_economy")).Options))
            await economy.Database.MigrateAsync();
        await using (var authority = new FinancialAuthorityDbContext(new DbContextOptionsBuilder<FinancialAuthorityDbContext>()
            .UseNpgsql(connection, p => p.MigrationsHistoryTable(FinancialAuthorityDbContext.History, FinancialAuthorityDbContext.Schema)).Options))
            await authority.Database.MigrateAsync();
        await using var runtime = new SocialRuntimeDbContext(new DbContextOptionsBuilder<SocialRuntimeDbContext>()
            .UseNpgsql(connection).Options);
        var migrator = runtime.GetService<IMigrator>();
        await runtime.Database.MigrateAsync();
        const string v2 = "andril_moderation.decide_ai_safety_flag_v2(uuid,uuid,text,uuid,text,bigint,timestamptz)";
        const string legacy = "andril_moderation.decide_ai_safety_flag(uuid,uuid,text,uuid,text,timestamptz)";
        Assert.True(await runtime.Database.SqlQuery<bool>($"SELECT to_regprocedure({v2}) IS NOT NULL AS \"Value\"").SingleAsync());
        await migrator.MigrateAsync("20261206100000_SocialMockResultAuthority");
        Assert.False(await runtime.Database.SqlQuery<bool>($"SELECT to_regprocedure({v2}) IS NOT NULL AS \"Value\"").SingleAsync());
        Assert.True(await runtime.Database.SqlQuery<bool>($"SELECT to_regprocedure({legacy}) IS NOT NULL AS \"Value\"").SingleAsync());
        await runtime.Database.MigrateAsync();
        Assert.True(await runtime.Database.SqlQuery<bool>($"SELECT to_regprocedure({v2}) IS NOT NULL AS \"Value\"").SingleAsync());
    }

    [Fact]
    public void WorkstreamBDbContexts_HaveNoPendingModelChanges()
    {
        var accountsOptions = new DbContextOptionsBuilder<AccountsDbContext>()
            .UseNpgsql("Host=127.0.0.1;Database=offline_check;Username=unused", npgsql =>
                npgsql.MigrationsHistoryTable("__EFMigrationsHistory", "andril_identity"))
            .Options;
        using var accountsDb = new AccountsDbContext(accountsOptions);
        Assert.False(accountsDb.Database.HasPendingModelChanges());

        var socialRuntimeOptions = new DbContextOptionsBuilder<SocialRuntimeDbContext>()
            .UseNpgsql("Host=127.0.0.1;Database=offline_check;Username=unused")
            .Options;
        using var socialRuntimeDb = new SocialRuntimeDbContext(socialRuntimeOptions);
        Assert.False(socialRuntimeDb.Database.HasPendingModelChanges());
    }

    [LocalPostgresFact]
    public async Task RestrictedRole_AdminStandingAndAiSafetyHumanReview_EnforceGrantAndSeparateReviewerFromOrdinaryAdmin()
    {
        await using var store = await SocialLifecycleDatabase.CreateAsync();

        var accountsOptions = new DbContextOptionsBuilder<AccountsDbContext>()
            .UseNpgsql(store.Database.ConnectionString, npgsql =>
                npgsql.MigrationsHistoryTable("__EFMigrationsHistory", "andril_identity"))
            .Options;
        await using (var accountsMigrate = new AccountsDbContext(accountsOptions))
            await accountsMigrate.Database.MigrateAsync();

        // Social session invalidation depends on the canonical M2 authority chain.
        await using (var economyPrerequisite = new EconomyDbContext(new DbContextOptionsBuilder<EconomyDbContext>()
            .UseNpgsql(store.Database.ConnectionString, p => p.MigrationsHistoryTable("__EFMigrationsHistory_Economy", "andril_economy")).Options))
            await economyPrerequisite.Database.MigrateAsync();
        await using (var authorityPrerequisite = new FinancialAuthorityDbContext(new DbContextOptionsBuilder<FinancialAuthorityDbContext>()
            .UseNpgsql(store.Database.ConnectionString, p => p.MigrationsHistoryTable(FinancialAuthorityDbContext.History, FinancialAuthorityDbContext.Schema)).Options))
            await authorityPrerequisite.Database.MigrateAsync();

        var socialRuntimeOptions = new DbContextOptionsBuilder<SocialRuntimeDbContext>()
            .UseNpgsql(store.Database.ConnectionString)
            .Options;
        await using (var srMigrate = new SocialRuntimeDbContext(socialRuntimeOptions))
            await srMigrate.Database.MigrateAsync();

        var operatorActor = await SocialQuestionnaireHttpPostgresTests.SeedAsync(store, active: true, minor: false, module: "social");
        var targetUser = await SocialQuestionnaireHttpPostgresTests.SeedAsync(store, active: true, minor: false, module: "social");
        var ordinaryAdmin = await SocialQuestionnaireHttpPostgresTests.SeedAsync(store, active: true, minor: false, module: "social");
        var humanReviewer = await SocialQuestionnaireHttpPostgresTests.SeedAsync(store, active: true, minor: false, module: "social");

        var roleName = "andril_b04_wsb_" + Guid.NewGuid().ToString("N")[..10];
        var rolePassword = "Wsb_" + Guid.NewGuid().ToString("N");
        var now = DateTimeOffset.UtcNow;
        var flagId = Guid.NewGuid();
        var conversationId = Guid.NewGuid();
        var messageId = Guid.NewGuid();

        await using (var owner = new NpgsqlConnection(store.Database.ConnectionString))
        {
            await owner.OpenAsync();
            await using var cmd = new NpgsqlCommand($"""
                CREATE ROLE "{roleName}" LOGIN PASSWORD '{rolePassword}' NOSUPERUSER NOCREATEDB NOCREATEROLE NOBYPASSRLS;
                GRANT USAGE ON SCHEMA andril_identity, andril_moderation TO "{roleName}";
                GRANT EXECUTE ON FUNCTION andril_identity.admin_read_user_standing(uuid, uuid) TO "{roleName}";
                GRANT EXECUTE ON FUNCTION andril_moderation.submit_ai_user_report(uuid, uuid, uuid, uuid, uuid, text, timestamptz) TO "{roleName}";
                GRANT EXECUTE ON FUNCTION andril_moderation.validate_ai_safety_flag(uuid, uuid, uuid, uuid, text) TO "{roleName}";
                GRANT EXECUTE ON FUNCTION andril_moderation.route_ai_safety_flag(uuid, uuid, uuid, uuid, uuid, uuid, text, timestamptz) TO "{roleName}";
                GRANT EXECUTE ON FUNCTION andril_moderation.decide_ai_safety_flag(uuid, uuid, text, uuid, text, timestamptz) TO "{roleName}";
                GRANT EXECUTE ON FUNCTION andril_moderation.decide_ai_safety_flag_v2(uuid, uuid, text, uuid, text, bigint, timestamptz) TO "{roleName}";
                GRANT EXECUTE ON FUNCTION andril_moderation.list_ai_safety_flags(uuid, text, integer) TO "{roleName}";
                GRANT EXECUTE ON FUNCTION andril_moderation.get_ai_safety_flag(uuid, uuid, text) TO "{roleName}";

                -- Ensure active owner states for canonical standing & admin_permission_current checks:
                INSERT INTO andril_identity.account_owner_states(account_id, state, revision, changed_at_utc)
                VALUES
                    (@opAcc, 'Active', 1, @now),
                    (@tgtAcc, 'Active', 1, @now),
                    (@ordAcc, 'Active', 1, @now),
                    (@revAcc, 'Active', 1, @now)
                ON CONFLICT (account_id) DO NOTHING;

                -- Grant users.standing.read to operatorActor only:
                INSERT INTO andril_identity.admin_permission_grants(
                    subject_id, permission, module_scope, active, revision, granted_at_utc, expires_at_utc, revoked_at_utc)
                VALUES
                    (@opSub, 'users.standing.read', '', true, 1, @now, @expiry, NULL),
                    (@ordSub, 'safety.ai.review', 'social', true, 1, @now, @expiry, NULL);

                -- Grant M2 human-reviewer decision authority ONLY to humanReviewer (ordinaryAdmin does NOT get reviewer_grants):
                INSERT INTO andril_moderation.reviewer_grants(
                    reviewer_account_id, module, grant_revision,
                    can_inspect_metadata, can_assign_reviewer, can_inspect_evidence, can_record_decision,
                    is_active, updated_at_utc)
                VALUES (@revAcc, 'social', @revGrantRev, true, false, true, true, true, @now);

                -- Seed validated serious AI safety flag:
                INSERT INTO andril_moderation.ai_safety_flags(
                    flag_id, actor_account_id, conversation_id, message_id, module, stage, content_digest,
                    evidence_revision, validated, serious_routing_policy_verified, purpose_approved,
                    evidence_handling_permission_verified, lifecycle_permits, decision_status, created_at_utc)
                VALUES (
                    @flagId, @tgtAcc, @convId, @msgId, 'social', 1, 'SHA256:DIGEST',
                    @evRev, true, true, true, true, true, 'PendingHumanReview', @now);
                """, owner);
            cmd.Parameters.AddWithValue("opAcc", operatorActor.Account);
            cmd.Parameters.AddWithValue("opSub", operatorActor.Subject);
            cmd.Parameters.AddWithValue("ordAcc", ordinaryAdmin.Account);
            cmd.Parameters.AddWithValue("ordSub", ordinaryAdmin.Subject);
            cmd.Parameters.AddWithValue("revAcc", humanReviewer.Account);
            cmd.Parameters.AddWithValue("revGrantRev", Guid.NewGuid());
            cmd.Parameters.AddWithValue("flagId", flagId);
            cmd.Parameters.AddWithValue("tgtAcc", targetUser.Account);
            cmd.Parameters.AddWithValue("convId", conversationId);
            cmd.Parameters.AddWithValue("msgId", messageId);
            cmd.Parameters.AddWithValue("evRev", Guid.NewGuid());
            cmd.Parameters.AddWithValue("now", now);
            cmd.Parameters.AddWithValue("expiry", now.AddHours(2));
            await cmd.ExecuteNonQueryAsync();
        }

        var restrictedConn = new NpgsqlConnectionStringBuilder(store.Database.ConnectionString)
        {
            Username = roleName,
            Password = rolePassword,
            Pooling = false
        }.ConnectionString;

        // 1. Verify B04-T06 user standing reader under restricted role (granted succeeds, ungranted returns empty):
        await using (var restricted = new NpgsqlConnection(restrictedConn))
        {
            await restricted.OpenAsync();
            await using var readGranted = new NpgsqlCommand(
                "SELECT owner_state, module_state FROM andril_identity.admin_read_user_standing(@op, @acc)", restricted);
            readGranted.Parameters.AddWithValue("op", operatorActor.Subject);
            readGranted.Parameters.AddWithValue("acc", targetUser.Account);
            await using (var r = await readGranted.ExecuteReaderAsync())
            {
                Assert.True(await r.ReadAsync());
                Assert.Equal("Active", r.GetString(0));
            }

            await using var readDenied = new NpgsqlCommand(
                "SELECT COUNT(*) FROM andril_identity.admin_read_user_standing(@op, @acc)", restricted);
            readDenied.Parameters.AddWithValue("op", ordinaryAdmin.Subject);
            readDenied.Parameters.AddWithValue("acc", targetUser.Account);
            Assert.Equal(0L, Convert.ToInt64(await readDenied.ExecuteScalarAsync()));
        }

        // 2. Verify B04-T10 PostgresAiSafetyReviewGateway under restricted role:
        var gatewayOptions = new DbContextOptionsBuilder<SocialRuntimeDbContext>()
            .UseNpgsql(restrictedConn)
            .Options;
        await using var gatewayDb = new SocialRuntimeDbContext(gatewayOptions);
        var gateway = new PostgresAiSafetyReviewGateway(gatewayDb);

        var actor = new AiAuthorizedActor(targetUser.Account, targetUser.Profile, AiModule.Social);
        var opRef = new AiOperationReference(actor, conversationId, Guid.NewGuid());
        var attemptRef = new AiGenerationAttemptReference(opRef, Guid.NewGuid());
        var safetySubject = new AiSafetySubject(attemptRef, messageId, Guid.NewGuid(), AiSafetyStage.UserInput, "fp-1");

        var assess = await gateway.AssessAsync(new AiSafetyAssessmentRequest(safetySubject, "private text", "SHA256:DIGEST"));
        Assert.Equal(AiSafetyOutcome.PolicyUnavailable, assess.Outcome);

        var reportReqId = Guid.NewGuid();
        var reportBinding = new AiReviewRequestBinding(actor, conversationId, messageId, reportReqId, AiReviewOrigin.UserReport, reportReqId);
        var ack1 = await gateway.SubmitUserReportAsync(reportBinding);
        var ack2 = await gateway.SubmitUserReportAsync(reportBinding);
        Assert.Equal(AiReviewAcknowledgementOutcome.Accepted, ack1.Outcome);
        Assert.Equal(ack1.ReceiptId, ack2.ReceiptId);

        var evidence = await gateway.ValidateFlagAsync(safetySubject, flagId);
        Assert.NotNull(evidence);
        Assert.True(evidence!.Validated);

        var flagReq1 = new AiReviewRequestBinding(actor, conversationId, messageId, Guid.NewGuid(), AiReviewOrigin.ValidatedFlag, flagId, safetySubject);
        var flagReq2 = new AiReviewRequestBinding(actor, conversationId, messageId, Guid.NewGuid(), AiReviewOrigin.ValidatedFlag, flagId, safetySubject);
        var routed1 = await gateway.RouteValidatedFlagAsync(flagReq1, evidence);
        var routed2 = await gateway.RouteValidatedFlagAsync(flagReq2, evidence);
        Assert.Equal(AiReviewAcknowledgementOutcome.Queued, routed1.Outcome);
        Assert.Equal(routed1.ReceiptId, routed2.ReceiptId);

        // Verify exact lookup (AD15) with revision and cross-module / ordinary isolation:
        var lookupUnauthorized = await gateway.GetFlagAsync(ordinaryAdmin.Account, flagId, "social");
        Assert.Equal("ReviewerUnauthorized", lookupUnauthorized.Outcome);
        var lookupCrossModule = await gateway.GetFlagAsync(humanReviewer.Account, flagId, "learning");
        Assert.Equal("ReviewerUnauthorized", lookupCrossModule.Outcome);
        var lookupOk = await gateway.GetFlagAsync(humanReviewer.Account, flagId, "social");
        Assert.Equal("Found", lookupOk.Outcome);
        Assert.Equal(1L, lookupOk.Flag!.Revision);

        // Stale expectedRevision -> Conflict without mutation:
        var stale = await gateway.RecordHumanDecisionAsync(flagId, humanReviewer.Account, "social", Guid.NewGuid(), "ContentRemoved", expectedRevision: 99);
        Assert.Equal("Conflict", stale.Outcome);
        Assert.Equal(1L, stale.Revision);

        // Ordinary admin with safety.ai.review CANNOT pass human-review gate; only granted M2 human reviewer can decide once:
        var deniedOrdinary = await gateway.RecordHumanDecisionAsync(flagId, ordinaryAdmin.Account, "social", Guid.NewGuid(), "ContentRemoved", expectedRevision: 1);
        Assert.Equal("ReviewerUnauthorized", deniedOrdinary.Outcome);

        var decisionId = Guid.NewGuid();
        var decided = await gateway.RecordHumanDecisionAsync(flagId, humanReviewer.Account, "social", decisionId, "ContentRemoved", expectedRevision: 1);
        Assert.Equal("Decided", decided.Outcome);
        Assert.Equal("ContentRemoved", decided.DecisionStatus);
        Assert.Equal(2L, decided.Revision);

        // Idempotent replay with identical decisionId -> Decided without bumping revision or duplicating audit:
        var replaySame = await gateway.RecordHumanDecisionAsync(flagId, humanReviewer.Account, "social", decisionId, "ContentRemoved", expectedRevision: 1);
        Assert.Equal("Decided", replaySame.Outcome);
        Assert.Equal(2L, replaySame.Revision);

        // Different decisionId or status -> Conflict:
        var replayConflict = await gateway.RecordHumanDecisionAsync(flagId, humanReviewer.Account, "social", Guid.NewGuid(), "Cleared", expectedRevision: 1);
        Assert.Equal("Conflict", replayConflict.Outcome);
        Assert.Equal(2L, replayConflict.Revision);

        // Verify durable audit row written atomically (super-user check):
        await using (var ownerCheck = new NpgsqlConnection(store.Database.ConnectionString))
        {
            await ownerCheck.OpenAsync();
            await using var auditCmd = new NpgsqlCommand(
                "SELECT count(*) FROM andril_moderation.ai_safety_flag_audit WHERE flag_id = @f AND decision_id = @d AND previous_revision = 1 AND new_revision = 2",
                ownerCheck);
            auditCmd.Parameters.AddWithValue("f", flagId);
            auditCmd.Parameters.AddWithValue("d", decisionId);
            Assert.Equal(1L, (long)(await auditCmd.ExecuteScalarAsync())!);
        }
    }
}

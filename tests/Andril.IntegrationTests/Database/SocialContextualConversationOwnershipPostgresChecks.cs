using System.Security.Claims;
using Andril.AI.ChatBox;
using Andril.AI.Interfaces;
using Andril.AI.Policies;
using Andril.API.Authorization.Social;
using Andril.Common.Accounts.Onboarding;
using Andril.Persistence.DbContexts;
using Andril.Persistence.Repositories.Economy.Authority;
using Andril.Persistence.Repositories.AI;
using Andril.Shared.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace Andril.IntegrationTests.Database;

// Invoked by the existing mandatory provider/local session regression. The
// database, restricted login, session registry and ownership rows are real;
// only the external provider observation is a controlled test dependency.
internal static class SocialContextualConversationOwnershipPostgresChecks
{
    internal static async Task RunAsync()
    {
        await using var fixture = await FinancialAuthorityDatabase.Create();
        await using (var social = new SocialDbContext(new DbContextOptionsBuilder<SocialDbContext>()
            .UseNpgsql(fixture.MigrationConnection, o => o.MigrationsHistoryTable(
                SocialDbContextFactory.MigrationsHistoryTableName, SocialDbContext.Schema)).Options))
            await social.Database.MigrateAsync();
        await using (var runtime = new SocialRuntimeDbContext(new DbContextOptionsBuilder<SocialRuntimeDbContext>()
            .UseNpgsql(fixture.MigrationConnection).Options))
        {
            await runtime.Database.MigrateAsync();
            const string signature = "andril_social_ai.complete_self_mock_result(uuid,uuid,uuid,uuid,uuid,uuid,uuid,uuid,bytea)";
            var migrations = runtime.Database.GetMigrations().ToArray();
            var mockIdx = Array.IndexOf(migrations, "20261206100000_SocialMockResultAuthority");
            Assert.True(mockIdx > 0, "SocialMockResultAuthority migration must exist.");
            var migrator = runtime.GetService<IMigrator>();
            Assert.True(await runtime.Database.SqlQuery<bool>($"SELECT to_regprocedure({signature}) IS NOT NULL AS \"Value\"").SingleAsync());
            // Published Down targets nine UUIDs, while Up creates eight.
            // In this disposable test only, reproduce the exact rollback error,
            // then emulate the corrected cleanup before re-applying canonical Up.
            var rollback = await Assert.ThrowsAsync<Npgsql.PostgresException>(
                () => migrator.MigrateAsync(migrations[mockIdx - 1]));
            Assert.Equal("42883", rollback.SqlState);
            Assert.Equal(1, await runtime.Database.SqlQueryRaw<int>("SELECT count(*) AS \"Value\" FROM andril_social.\"__EFMigrationsHistory_SocialRuntime\" WHERE \"MigrationId\" = '20261206100000_SocialMockResultAuthority'").SingleAsync());
            Assert.True(await runtime.Database.SqlQuery<bool>($"SELECT to_regprocedure({signature}) IS NOT NULL AS \"Value\"").SingleAsync());
            // Never run recovery surgery against a hosted or persistent database.
            // The failed EF migration is transactional; its history remains applied.
            await runtime.Database.ExecuteSqlRawAsync($"DROP FUNCTION {signature}");
            await runtime.Database.ExecuteSqlRawAsync("DELETE FROM andril_social.\"__EFMigrationsHistory_SocialRuntime\" WHERE \"MigrationId\" = '20261206100000_SocialMockResultAuthority'");
            await migrator.MigrateAsync();
            Assert.True(await runtime.Database.SqlQuery<bool>($"SELECT to_regprocedure({signature}) IS NOT NULL AS \"Value\"").SingleAsync());
        }

        var profileA = Guid.NewGuid();
        var profileB = Guid.NewGuid();
        foreach (var pair in new[] { (fixture.AccountA,fixture.SubjectA,profileA), (fixture.AccountB,fixture.SubjectB,profileB) })
            await fixture.Sql(fixture.MigrationConnection, """
                BEGIN;
                SELECT set_config('andril.account',@p0::text,true),set_config('andril.subject',@p1::text,true),set_config('andril.module','social',true);
                INSERT INTO andril_identity.private_module_profiles(id,account_id,module,created_at_utc)
                    VALUES(@p2,@p0,'social',clock_timestamp());
                INSERT INTO andril_identity.account_demographics(account_id,date_of_birth,gender,created_at_utc,updated_at_utc)
                    VALUES(@p0,current_date-interval '28 years','fixture',clock_timestamp(),clock_timestamp());
                INSERT INTO andril_identity.account_starter_memberships(account_id,module,activated_at_utc,social_opt_in_at_utc)
                    VALUES(@p0,'social',statement_timestamp(),statement_timestamp());
                INSERT INTO andril_identity.account_module_lifecycles(account_id,module,state,revision)
                    VALUES(@p0,'social','active',1);
                COMMIT;
                """, pair.Item1,pair.Item2,pair.Item3);
        await fixture.Sql(fixture.MigrationConnection, $"""
            GRANT USAGE ON SCHEMA andril_social,andril_social_ai TO "{fixture.ReaderRole}";
            GRANT EXECUTE ON FUNCTION andril_social.social_safety_lock(),
                andril_social_ai.read_self_context_actor_epoch(uuid,uuid,uuid,uuid),
                andril_social_ai.read_selected_self_context(uuid,uuid,uuid,uuid,uuid),
                andril_social_ai.read_interrupted_self_context(uuid,uuid,uuid,uuid,uuid),
                andril_social_ai.is_current_module_epoch(uuid,uuid,uuid),
                andril_social_ai.create_self_context(uuid,uuid,uuid,uuid,uuid,uuid),
                andril_social_ai.read_self_context(uuid,uuid,uuid,uuid,uuid,uuid,uuid),
                andril_social_ai.close_self_context(uuid,uuid,uuid,uuid,uuid,uuid,uuid),
                andril_social_ai.record_self_interaction(uuid,uuid,uuid,uuid,uuid,uuid,uuid,uuid,integer,text,uuid),
                andril_social_ai.read_self_interaction(uuid,uuid),
                andril_social_ai.continue_self_context(uuid,uuid,uuid,uuid,uuid,uuid,uuid,uuid),
                andril_social_ai.operate_self_consent(uuid,uuid,uuid,uuid,uuid,uuid,text,uuid,uuid,uuid) TO "{fixture.ReaderRole}";
            """);

        var a = new AiAuthorizedActor(fixture.AccountA,profileA,AiModule.Social);
        var b = new AiAuthorizedActor(fixture.AccountB,profileB,AiModule.Social);
        var owner = Authority(fixture.SubjectA,fixture.SessionA, out var ownerSessions);
        var canonical = new PostgresSocialConsentTransactionAuthority(new CurrentUser(fixture.SubjectA),
            () => fixture.SessionA, new SocialConsentRuntimeEvidenceAdapter(ownerSessions, owner), useSelfContextOwnership: true);
        var foreign = Authority(fixture.SubjectB,fixture.SessionB, out _);
        var repository = new PostgresSocialContextualConsentRepository(
            new DbContextOptionsBuilder<SocialDbContext>().UseNpgsql(fixture.ReaderConnection).Options,
            canonical, functionOnlySelfContext: true);
        await using var db = new SocialDbContext(new DbContextOptionsBuilder<SocialDbContext>()
            .UseNpgsql(fixture.ReaderConnection).Options);
        var request = Guid.NewGuid();
        Assert.Null(await owner.CreateAsync(db,a,fixture.SessionA,request));
        Andril.AI.Policies.AiConsentReference reference;
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            Assert.True(await db.Database.SqlQueryRaw<bool>("""
                SELECT NOT has_table_privilege(current_user,'andril_social_ai.consents','SELECT,INSERT,UPDATE,DELETE')
                    AND NOT has_table_privilege(current_user,'andril_social_ai.consent_requests','SELECT,INSERT,UPDATE,DELETE')
                    AND NOT has_table_privilege(current_user,'andril_social_ai.consent_decision_audit','SELECT,INSERT,UPDATE,DELETE')
                    AND NOT has_table_privilege(current_user,'andril_social_ai.self_context_ownership','SELECT,INSERT,UPDATE,DELETE')
                    AND NOT has_function_privilege(current_user,
                        'andril_social_ai.self_context_actor_current(uuid,uuid,uuid,uuid,uuid)','EXECUTE') AS "Value"
                """).SingleAsync());
            Assert.Null(await owner.CreateAsync(db,b,fixture.SessionA,request));
            Assert.Null(await owner.CreateAsync(db,a with { Module=AiModule.Learning },fixture.SessionA,request));
            Assert.Null(await owner.CreateAsync(db,a,fixture.SessionB,request));
            Assert.True(await ownerSessions.VerifyAsync(db,fixture.AccountA,fixture.SessionA),
                "Independent owner fixture session must remain current.");
            Assert.NotNull(await db.Database.SqlQuery<Guid?>($"""
                SELECT andril_social_ai.read_self_context_actor_epoch({fixture.SubjectA},{fixture.AccountA},
                    {profileA},{fixture.SessionA}) AS "Value"
                """).SingleAsync());
            reference = Assert.IsType<Andril.AI.Policies.AiConsentReference>(
                await owner.CreateAsync(db,a,fixture.SessionA,request));
            Assert.NotEqual(request,reference.Operation.ConversationId);
            Assert.NotEqual(request,reference.Operation.OperationId);
            Assert.Equal(reference,await owner.CreateAsync(db,a,fixture.SessionA,request));
            Assert.Null(await owner.CreateAsync(db,a,fixture.SessionA,Guid.NewGuid()));
            Assert.NotNull(await owner.ReadScopeAsync(db,reference,default));
            var canonicalEvidence = await canonical.ResolveAsync(db,reference.Operation,reference.Purpose,default);
            Assert.NotNull(canonicalEvidence);
            Assert.True(Andril.AI.Policies.AiContextualConsentPolicy.ValidLifecycle(reference,canonicalEvidence!.Lifecycle));
            Assert.Null(await canonical.ResolveAsync(db,reference.Operation with { OperationId=Guid.NewGuid() },reference.Purpose,default));
            Assert.Null(await owner.ReadScopeAsync(db,reference with
                { Operation=reference.Operation with { ConversationId=Guid.NewGuid() } },default));
            Assert.Null(await owner.ReadScopeAsync(db,reference with
                { Operation=reference.Operation with { OperationId=Guid.NewGuid() } },default));
            Assert.Null(await foreign.ReadScopeAsync(db,reference with
                { Operation=reference.Operation with { Actor=b },SessionEpoch=fixture.SessionB },default));
            Assert.Null(await owner.ReadInteractionAsync(db,Guid.NewGuid(),default));
            var explicitRequest = Guid.NewGuid();
            var evidence = await owner.RecordInteractionAsync(db,reference,explicitRequest,SocialConsentInteractionKind.ExplicitRequest,null);
            Assert.NotNull(evidence);
            Assert.Equal(evidence,await owner.RecordInteractionAsync(db,reference,explicitRequest,SocialConsentInteractionKind.ExplicitRequest,null));
            Assert.Null(await owner.RecordInteractionAsync(db,reference,Guid.NewGuid(),SocialConsentInteractionKind.ExplicitRequest,null));
            Assert.Null(await owner.RecordInteractionAsync(db,reference,explicitRequest,SocialConsentInteractionKind.Allow,Guid.NewGuid()));
            var observation = Assert.IsType<SocialConsentInteractionObservation>(await owner.ReadInteractionAsync(db,evidence!.Value,default));
            Assert.Equal(reference,observation.Reference);
            Assert.Equal(explicitRequest,observation.RequestId);
            Assert.Equal(SocialConsentInteractionKind.ExplicitRequest,observation.Kind);
            Assert.True(await canonical.VerifyNewRequestAsync(db,
                new AiConsentOfferRequest(reference,explicitRequest,evidence.Value),default));
            Assert.False(await canonical.VerifyNewRequestAsync(db,
                new AiConsentOfferRequest(reference,Guid.NewGuid(),evidence.Value),default));
            Assert.Null(await foreign.ReadInteractionAsync(db,evidence.Value,default));
            Assert.Null(await owner.ContinueAsync(db,reference,Guid.NewGuid()));
            await tx.CommitAsync();
        }
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            Assert.True(await owner.CloseAsync(db,reference));
            Assert.Null(await owner.ReadScopeAsync(db,reference,default));
            Assert.Null(await owner.CreateAsync(db,a,fixture.SessionA,request));
            reference = Assert.IsType<Andril.AI.Policies.AiConsentReference>(
                await owner.CreateAsync(db,a,fixture.SessionA,Guid.NewGuid()));
            await tx.CommitAsync();
        }

        // Exercise the canonical repository with a function-only restricted login.
        var offerRequest = Guid.NewGuid();
        Guid offerEvidence;
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            offerEvidence = (await owner.RecordInteractionAsync(db,reference,offerRequest,
                SocialConsentInteractionKind.ExplicitRequest,null))!.Value;
            await tx.CommitAsync();
        }
        var offered = await repository.IssueOfferForVerifiedRequestAsync(reference.Operation,reference.Purpose,offerRequest,offerEvidence);
        Assert.Equal(AiConsentOutcome.Offered,offered.Outcome);
        Assert.Equal(reference,await repository.RecoverExistingReferenceAsync(reference.Operation,reference.Purpose));
        Assert.Equal(AiConsentOutcome.AlreadyRecorded,(await repository.IssueOfferForVerifiedRequestAsync(
            reference.Operation,reference.Purpose,offerRequest,offerEvidence)).Outcome);
        var revision = offered.Snapshot!.Revision;
        Guid declineRequest;
        Guid declineEvidence;
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            Assert.False(await owner.CloseAsync(db,reference));
            Assert.Null(await owner.ContinueAsync(db,reference,Guid.NewGuid()));
            var requestId = Guid.NewGuid();
            declineRequest = requestId;
            Assert.Null(await owner.RecordInteractionAsync(db,reference,requestId,SocialConsentInteractionKind.NotNow,Guid.NewGuid()));
            var eventId = await owner.RecordInteractionAsync(db,reference,requestId,SocialConsentInteractionKind.NotNow,revision);
            Assert.NotNull(eventId);
            declineEvidence = eventId!.Value;
            var decision = Assert.IsType<SocialConsentInteractionObservation>(await owner.ReadInteractionAsync(db,eventId!.Value,default));
            Assert.Equal(revision,decision.OfferRevision);
            Assert.Equal(SocialConsentInteractionKind.NotNow,decision.Kind);
            Assert.True(await canonical.VerifyDecisionAsync(db,
                new AiConsentDecisionRequest(reference,requestId,revision,Andril.AI.Policies.AiConsentDecision.NotNow,eventId.Value),default));
            Assert.False(await canonical.VerifyDecisionAsync(db,
                new AiConsentDecisionRequest(reference,requestId,revision,Andril.AI.Policies.AiConsentDecision.Allow,eventId.Value),default));
            Assert.Null(await owner.RecordInteractionAsync(db,reference,Guid.NewGuid(),SocialConsentInteractionKind.Allow,revision));
            await tx.CommitAsync();
        }
        var declined = await repository.ApplyAsync(new AiConsentDecisionRequest(reference,declineRequest,revision,
            AiConsentDecision.NotNow,declineEvidence),offered.Lifecycle!);
        Assert.Equal(AiConsentOutcome.DecisionRecorded,declined.Outcome);
        Assert.Equal(AiConsentState.Declined,declined.Snapshot!.State);
        Assert.Null(await repository.RecoverExistingReferenceAsync(reference.Operation,reference.Purpose));
        Assert.Equal(AiConsentOutcome.Conflict,(await repository.IssueOfferForVerifiedRequestAsync(
            reference.Operation,reference.Purpose,offerRequest,offerEvidence)).Outcome);
        Assert.Equal(AiConsentOutcome.Conflict,(await repository.ApplyAsync(new AiConsentDecisionRequest(
            reference,declineRequest,revision,AiConsentDecision.Allow,declineEvidence),declined.Lifecycle!)).Outcome);
        Guid nextRequest;
        Guid nextEvidence;
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            var previous = reference;
            var requestId = Guid.NewGuid();
            nextRequest = requestId;
            var continued = await owner.ContinueAsync(db,previous,requestId);
            Assert.NotNull(continued);
            reference = continued!.Value.Reference;
            nextEvidence = continued.Value.EvidenceId;
            Assert.Equal(previous.Operation.ConversationId,reference.Operation.ConversationId);
            Assert.NotEqual(previous.Operation.OperationId,reference.Operation.OperationId);
            Assert.Equal(continued,await owner.ContinueAsync(db,previous,requestId));
            Assert.Null(await owner.ContinueAsync(db,previous,Guid.NewGuid()));
            Assert.Null(await owner.ReadScopeAsync(db,previous,default));
            var explicitEvent = Assert.IsType<SocialConsentInteractionObservation>(
                await owner.ReadInteractionAsync(db,continued.Value.EvidenceId,default));
            Assert.Equal(reference,explicitEvent.Reference);
            Assert.Equal(requestId,explicitEvent.RequestId);
            Assert.Equal(SocialConsentInteractionKind.ExplicitRequest,explicitEvent.Kind);
            await tx.CommitAsync();
        }

        var nextOffer = await repository.IssueOfferForVerifiedRequestAsync(reference.Operation,reference.Purpose,nextRequest,nextEvidence);
        Assert.Equal(AiConsentOutcome.Offered,nextOffer.Outcome);
        var allowRequest = Guid.NewGuid();
        Guid allowEvidence;
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            allowEvidence = (await owner.RecordInteractionAsync(db,reference,allowRequest,
                SocialConsentInteractionKind.Allow,nextOffer.Snapshot!.Revision))!.Value;
            await tx.CommitAsync();
        }
        var grant = await repository.ApplyAsync(new AiConsentDecisionRequest(reference,allowRequest,
            nextOffer.Snapshot!.Revision,AiConsentDecision.Allow,allowEvidence),nextOffer.Lifecycle!);
        Assert.Equal(AiConsentState.GrantedUnused,grant.Snapshot!.State);
        Assert.Equal(AiConsentOutcome.Denied,(await repository.ApplyAsync(new AiConsentStartRequest(reference,
            Guid.NewGuid(),grant.Snapshot.Revision,Guid.NewGuid()),grant.Lifecycle!)).Outcome);
        // The deployed consent-only runtime cannot execute the internal attempt
        // candidate. Temporarily grant only this function in the disposable fixture.
        const string attemptFunction="andril_social_ai.operate_self_attempt_metadata(uuid,uuid,uuid,uuid,uuid,uuid,text,uuid,uuid)";
        Assert.False(await db.Database.SqlQuery<bool>($"""
            SELECT has_function_privilege(current_user,{attemptFunction},'EXECUTE') AS "Value"
            """).SingleAsync());
        Assert.Null(await repository.IssueServerAttemptMetadataAsync(reference,grant.Snapshot.Revision));
        await fixture.Sql(fixture.MigrationConnection,$"""
            GRANT EXECUTE ON FUNCTION {attemptFunction} TO "{fixture.ReaderRole}";
            """);
        await using (var tx=await db.Database.BeginTransactionAsync())
        {
            Assert.NotNull(await canonical.ResolveAsync(db,reference.Operation,reference.Purpose,default));
            var grantRevision=grant.Snapshot.Revision;
            Assert.Null(await Attempt(db,reference,"issue",Guid.NewGuid(),null));
            Assert.Null(await Attempt(db,reference,"issue",grantRevision,Guid.NewGuid()));
            Assert.Null(await Attempt(db,reference with {ModuleEpoch=Guid.NewGuid()},"issue",grantRevision,null));
            Assert.Null(await Attempt(db,reference with {Operation=reference.Operation with {Actor=b}},"issue",grantRevision,null));
            var issued=Assert.IsType<AttemptMetadata>(await Attempt(db,reference,"issue",grantRevision,null));
            Assert.NotEqual(Guid.Empty,issued.AttemptId);
            Assert.NotEqual(grantRevision,issued.ConsentRevision);
            Assert.Null(await Attempt(db,reference,"issue",grantRevision,null));
            Assert.Null(await Attempt(db,reference,"issue",issued.ConsentRevision,null));
            Assert.Null(await Attempt(db,reference,"check",grantRevision,issued.AttemptId));
            Assert.Null(await Attempt(db,reference,"check",issued.ConsentRevision,Guid.NewGuid()));
            Assert.Equal(issued,await Attempt(db,reference,"check",issued.ConsentRevision,issued.AttemptId));
            var fenced=Assert.IsType<AttemptMetadata>(await Attempt(db,reference,"fence",issued.ConsentRevision,issued.AttemptId));
            Assert.Equal(issued.AttemptId,fenced.AttemptId);
            Assert.NotEqual(issued.ConsentRevision,fenced.ConsentRevision);
            Assert.Null(await Attempt(db,reference,"check",issued.ConsentRevision,issued.AttemptId));
            Assert.Null(await Attempt(db,reference,"issue",fenced.ConsentRevision,null));
            // No live attempt is left behind; canonical withdrawal is tested below.
            await tx.RollbackAsync();
        }
        // Age the disposable row using the migration owner only for fixture
        // setup. Verify expiry through the actual restricted authenticated login.
        await using (var agedDb=new SocialDbContext(new DbContextOptionsBuilder<SocialDbContext>()
            .UseNpgsql(fixture.MigrationConnection).Options))
        {
            ConsentTimes original;
            await using (var setup=await agedDb.Database.BeginTransactionAsync())
            {
                original=await agedDb.Database.SqlQuery<ConsentTimes>($"""
                    SELECT offered_at_utc AS "OfferedAt",granted_at_utc AS "GrantedAt"
                    FROM andril_social_ai.consents WHERE operation_id={reference.Operation.OperationId}
                    """).SingleAsync();
                Assert.Equal(1,await agedDb.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE andril_social_ai.consents SET offered_at_utc=clock_timestamp()-interval '7 minutes',
                        granted_at_utc=clock_timestamp()-interval '5 minutes'
                    WHERE operation_id={reference.Operation.OperationId}
                    """));
                await setup.CommitAsync();
            }
            try
            {
                await using var expiryTx=await db.Database.BeginTransactionAsync();
                Assert.NotNull(await canonical.ResolveAsync(db,reference.Operation,reference.Purpose,default));
                Assert.Null(await Attempt(db,reference,"issue",grant.Snapshot.Revision,null));
                await expiryTx.RollbackAsync();
            }
            finally
            {
                await using var restore=await agedDb.Database.BeginTransactionAsync();
                Assert.Equal(1,await agedDb.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE andril_social_ai.consents SET offered_at_utc={original.OfferedAt},
                        granted_at_utc={original.GrantedAt}
                    WHERE operation_id={reference.Operation.OperationId}
                    """));
                await restore.CommitAsync();
            }
        }
        // Commit a real server-issued attempt through the canonical repository,
        // with two competing requests. Exactly one may consume the original grant.
        Assert.Null(await repository.IssueServerAttemptMetadataAsync(reference,Guid.NewGuid()));
        Assert.Null(await repository.IssueServerAttemptMetadataAsync(reference with {ModuleEpoch=Guid.NewGuid()},grant.Snapshot.Revision));
        var competing=await Task.WhenAll(
            repository.IssueServerAttemptMetadataAsync(reference,grant.Snapshot.Revision),
            repository.IssueServerAttemptMetadataAsync(reference,grant.Snapshot.Revision));
        var pending=Assert.Single(competing.OfType<AiConsentPendingReference>());
        Assert.Equal(reference,pending.Reference);
        Assert.NotEqual(Guid.Empty,pending.AttemptId);
        Assert.NotEqual(grant.Snapshot.Revision,pending.ConsentRevision);
        Assert.Null(await repository.IssueServerAttemptMetadataAsync(reference,grant.Snapshot.Revision));
        Assert.True(await repository.CheckServerAttemptMetadataAsync(pending));
        Assert.False(await repository.CheckServerAttemptMetadataAsync(pending with {AttemptId=Guid.NewGuid()}));
        Assert.False(await repository.CheckServerAttemptMetadataAsync(pending with {ConsentRevision=grant.Snapshot.Revision}));
        Assert.False(await repository.FenceServerAttemptMetadataAsync(pending with {AttemptId=Guid.NewGuid()}));
        // Metadata alone cannot authorize provider continuation or execution.
        Assert.Equal(AiConsentOutcome.Denied,(await repository.CheckPendingAsync(pending,grant.Lifecycle!)).Outcome);
        Assert.Equal(AiConsentOutcome.Denied,(await repository.ClaimExecutionAsync(pending)).Outcome);
        await fixture.Sql(fixture.MigrationConnection,$"""
            REVOKE EXECUTE ON FUNCTION {attemptFunction} FROM "{fixture.ReaderRole}";
            """);
        Assert.False(await db.Database.SqlQuery<bool>($"""
            SELECT has_function_privilege(current_user,{attemptFunction},'EXECUTE') AS "Value"
            """).SingleAsync());
        Assert.False(await repository.CheckServerAttemptMetadataAsync(pending));
        Assert.False(await repository.FenceServerAttemptMetadataAsync(pending));
        var withdrawn = await repository.ApplyAsync(new AiConsentWithdrawalRequest(reference,Guid.NewGuid()),grant.Lifecycle!);
        Assert.Equal(AiConsentOutcome.Withdrawn,withdrawn.Outcome);
        Assert.Equal(AiConsentState.Revoked,withdrawn.Snapshot!.State);
        Assert.Null(withdrawn.Snapshot.AttemptId);
        Assert.Null(withdrawn.Snapshot.StartedAtUtc);
        Assert.Equal(AiConsentOutcome.Revoked,(await repository.ReadStatusAsync(reference,grant.Lifecycle!)).Outcome);
        // Verify the persisted fence using the disposable restricted test grant,
        // not an unrestricted table read or a provider call.
        await fixture.Sql(fixture.MigrationConnection,$"""
            GRANT EXECUTE ON FUNCTION {attemptFunction} TO "{fixture.ReaderRole}";
            """);
        Assert.False(await repository.CheckServerAttemptMetadataAsync(pending));
        Assert.False(await repository.FenceServerAttemptMetadataAsync(pending));
        await using (var revokedTx=await db.Database.BeginTransactionAsync())
        {
            Assert.NotNull(await canonical.ResolveAsync(db,reference.Operation,reference.Purpose,default));
            Assert.Null(await Attempt(db,reference,"check",pending.ConsentRevision,pending.AttemptId));
            Assert.Null(await Attempt(db,reference,"issue",withdrawn.Snapshot.Revision,null));
            await revokedTx.RollbackAsync();
        }
        await fixture.Sql(fixture.MigrationConnection,$"""
            REVOKE EXECUTE ON FUNCTION {attemptFunction} FROM "{fixture.ReaderRole}";
            """);

        await fixture.Sql(fixture.MigrationConnection, """
            BEGIN;
            SELECT set_config('andril.account',@p0::text,true),set_config('andril.subject',@p1::text,true),set_config('andril.module','social',true);
            UPDATE andril_identity.account_module_lifecycles
            SET state='inactive',revision=revision+1,state_changed_at_utc=statement_timestamp()
            WHERE account_id=@p0 AND module='social';
            COMMIT;
            """,fixture.AccountA,fixture.SubjectA);
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            Assert.Null(await owner.ReadScopeAsync(db,reference,default));
            Assert.Null(await owner.CreateAsync(db,a,fixture.SessionA,Guid.NewGuid()));
            await tx.RollbackAsync();
        }
        await fixture.Sql(fixture.MigrationConnection, """
            BEGIN;
            SELECT set_config('andril.account',@p0::text,true),set_config('andril.subject',@p1::text,true),set_config('andril.module','social',true);
            UPDATE andril_identity.account_module_lifecycles
            SET state='active',revision=revision+1,state_changed_at_utc=statement_timestamp()
            WHERE account_id=@p0 AND module='social';
            COMMIT;
            """,fixture.AccountA,fixture.SubjectA);
        var finalRequest=Guid.NewGuid();
        Guid finalEvidence;
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            Assert.Null(await owner.ReadScopeAsync(db,reference,default));
            reference = Assert.IsType<Andril.AI.Policies.AiConsentReference>(
                await owner.CreateAsync(db,a,fixture.SessionA,finalRequest));
            finalEvidence=(await owner.RecordInteractionAsync(db,reference,finalRequest,
                SocialConsentInteractionKind.ExplicitRequest,null))!.Value;
            await tx.CommitAsync();
        }
        var finalOffer=await repository.IssueOfferForVerifiedRequestAsync(reference.Operation,reference.Purpose,
            finalRequest,finalEvidence);
        Assert.Equal(AiConsentOutcome.Offered,finalOffer.Outcome);
        var finalAllow=Guid.NewGuid();
        Guid finalAllowEvidence;
        await using (var tx=await db.Database.BeginTransactionAsync())
        {
            finalAllowEvidence=(await owner.RecordInteractionAsync(db,reference,finalAllow,
                SocialConsentInteractionKind.Allow,finalOffer.Snapshot!.Revision))!.Value;
            await tx.CommitAsync();
        }
        var finalGrant=await repository.ApplyAsync(new AiConsentDecisionRequest(reference,finalAllow,
            finalOffer.Snapshot!.Revision,AiConsentDecision.Allow,finalAllowEvidence),finalOffer.Lifecycle!);
        Assert.Equal(AiConsentState.GrantedUnused,finalGrant.Snapshot!.State);
        const string mockFunction="andril_social_ai.complete_self_mock_result(uuid,uuid,uuid,uuid,uuid,uuid,uuid,uuid,bytea)";
        await fixture.Sql(fixture.MigrationConnection,$"""
            GRANT EXECUTE ON FUNCTION {attemptFunction},{mockFunction} TO "{fixture.ReaderRole}";
            """);
        var completedPending=Assert.IsType<AiConsentPendingReference>(
            await repository.IssueServerAttemptMetadataAsync(reference,finalGrant.Snapshot.Revision));
        var digest=System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes("[MOCK] Social AI test response."));
        Assert.False(await repository.CompleteServerMockResultAsync(completedPending with
            { AttemptId=Guid.NewGuid() },digest));
        Assert.False(await repository.CompleteServerMockResultAsync(completedPending,
            new byte[31]));
        Assert.True(await repository.CompleteServerMockResultAsync(completedPending,digest));
        Assert.False(await repository.CompleteServerMockResultAsync(completedPending,digest));
        Assert.False(await repository.CompleteServerMockResultAsync(completedPending with
            { Reference=reference with { Operation=reference.Operation with { Actor=b } } },digest));
        var raceRequest=Guid.NewGuid();
        Guid raceEvidence;
        await using (var tx=await db.Database.BeginTransactionAsync())
        {
            var continued=Assert.IsType<ValueTuple<AiConsentReference,Guid>>(
                await owner.ContinueAsync(db,reference,raceRequest));
            reference=continued.Item1;
            raceEvidence=continued.Item2;
            await tx.CommitAsync();
        }
        var raceOffer=await repository.IssueOfferForVerifiedRequestAsync(reference.Operation,
            reference.Purpose,raceRequest,raceEvidence);
        Assert.Equal(AiConsentOutcome.Offered,raceOffer.Outcome);
        var raceAllow=Guid.NewGuid();
        Guid raceAllowEvidence;
        await using (var tx=await db.Database.BeginTransactionAsync())
        {
            raceAllowEvidence=(await owner.RecordInteractionAsync(db,reference,raceAllow,
                SocialConsentInteractionKind.Allow,raceOffer.Snapshot!.Revision))!.Value;
            await tx.CommitAsync();
        }
        var raceGrant=await repository.ApplyAsync(new AiConsentDecisionRequest(reference,raceAllow,
            raceOffer.Snapshot!.Revision,AiConsentDecision.Allow,raceAllowEvidence),raceOffer.Lifecycle!);
        var racePending=Assert.IsType<AiConsentPendingReference>(
            await repository.IssueServerAttemptMetadataAsync(reference,raceGrant.Snapshot!.Revision));
        var completion=repository.CompleteServerMockResultAsync(racePending,digest);
        var withdrawal=repository.ApplyAsync(new AiConsentWithdrawalRequest(reference,Guid.NewGuid()),
            raceGrant.Lifecycle!);
        await Task.WhenAll(completion,withdrawal);
        Assert.Equal(completion.Result,
            withdrawal.Result.Outcome==AiConsentOutcome.CompletedWithdrawalPolicyPending);
        Assert.Contains(withdrawal.Result.Outcome,new[]{
            AiConsentOutcome.Withdrawn,AiConsentOutcome.CompletedWithdrawalPolicyPending});
        Assert.False(await repository.CompleteServerMockResultAsync(racePending,digest));
        // A completed operation cannot be replayed; an explicit continuation
        // creates a distinct server-owned operation for the logout race below.
        var lateRequest=Guid.NewGuid();
        Guid lateEvidence;
        await using (var tx=await db.Database.BeginTransactionAsync())
        {
            var continuation=Assert.IsType<ValueTuple<AiConsentReference,Guid>>(
                await owner.ContinueAsync(db,reference,lateRequest));
            reference=continuation.Item1;
            lateEvidence=continuation.Item2;
            await tx.CommitAsync();
        }
        finalOffer=await repository.IssueOfferForVerifiedRequestAsync(reference.Operation,reference.Purpose,
            lateRequest,lateEvidence);
        Assert.Equal(AiConsentOutcome.Offered,finalOffer.Outcome);
        finalAllow=Guid.NewGuid();
        await using (var tx=await db.Database.BeginTransactionAsync())
        {
            finalAllowEvidence=(await owner.RecordInteractionAsync(db,reference,finalAllow,
                SocialConsentInteractionKind.Allow,finalOffer.Snapshot!.Revision))!.Value;
            await tx.CommitAsync();
        }
        finalGrant=await repository.ApplyAsync(new AiConsentDecisionRequest(reference,finalAllow,
            finalOffer.Snapshot!.Revision,AiConsentDecision.Allow,finalAllowEvidence),finalOffer.Lifecycle!);
        Assert.Equal(AiConsentState.GrantedUnused,finalGrant.Snapshot!.State);
        await fixture.Sql(fixture.MigrationConnection,$"""
            REVOKE EXECUTE ON FUNCTION {mockFunction} FROM "{fixture.ReaderRole}";
            """);
        var finalPending=Assert.IsType<AiConsentPendingReference>(
            await repository.IssueServerAttemptMetadataAsync(reference,finalGrant.Snapshot.Revision));
        await fixture.Sql(fixture.MigrationConnection,$"""
            REVOKE EXECUTE ON FUNCTION {attemptFunction} FROM "{fixture.ReaderRole}";
            """);

        // A deterministic in-process provider substitute: no network, content
        // storage, provider grant or production dispatch. Hold its response until
        // the real session authority has invalidated the pending operation.
        await fixture.Sql(fixture.MigrationConnection,$"""
            GRANT EXECUTE ON FUNCTION {attemptFunction} TO "{fixture.ReaderRole}";
            """);
        Assert.True(await repository.CheckServerAttemptMetadataAsync(finalPending));
        var mockResponse = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<string?> DeliverMockAsync()
        {
            if (!await repository.CheckServerAttemptMetadataAsync(finalPending)) return null;
            var response = await mockResponse.Task;
            return await repository.CheckServerAttemptMetadataAsync(finalPending) ? response : null;
        }
        var delivery = DeliverMockAsync();

        // The actual M2 writer is used by the HTTP fixture for B's logout.
        // It must not change A's started metadata.
        // The HTTP runtime must start without the test-only attempt privilege.
        // The pending metadata and held mock response remain intact across B's logout.
        await fixture.Sql(fixture.MigrationConnection,$"""
            REVOKE EXECUTE ON FUNCTION {attemptFunction} FROM "{fixture.ReaderRole}";
            """);
        await SocialContextualAcquisitionHttpChecks.RunAsync(fixture,a,b);
        await fixture.Sql(fixture.MigrationConnection,$"""
            GRANT EXECUTE ON FUNCTION {attemptFunction} TO "{fixture.ReaderRole}";
            """);
        await using var inspection=new SocialDbContext(new DbContextOptionsBuilder<SocialDbContext>()
            .UseNpgsql(fixture.MigrationConnection).Options);
        async Task<int> State()=>await inspection.Database.SqlQuery<int>($"""
            SELECT state AS "Value" FROM andril_social_ai.consents WHERE operation_id={reference.Operation.OperationId}
            """).SingleAsync();
        async Task<int> Invalidations()=>await inspection.Database.SqlQuery<int>($"""
            SELECT count(*)::integer AS "Value" FROM andril_social_ai.consent_invalidations
            WHERE operation_id={reference.Operation.OperationId} AND reason=2
            """).SingleAsync();
        Assert.Equal(3,await State());
        Assert.Equal(0,await Invalidations());
        Assert.True(await repository.CheckServerAttemptMetadataAsync(finalPending));
        var sessionEvent=Guid.NewGuid();
        await SocialContextualAcquisitionHttpChecks.RunMockDeliveryAsync(fixture,a,b,
            () => repository.CheckServerAttemptMetadataAsync(finalPending),
            async () => { Assert.Equal(2L,await fixture.SessionEvent(fixture.A,"invalidate",1,sessionEvent)); });
        Assert.Equal(6,await State());
        Assert.Equal(1,await Invalidations());
        mockResponse.SetResult("fixture-only recommendation");
        Assert.Null(await delivery);
        Assert.False(await repository.CheckServerAttemptMetadataAsync(finalPending));
        await fixture.Sql(fixture.MigrationConnection,$"""
            GRANT EXECUTE ON FUNCTION {mockFunction} TO "{fixture.ReaderRole}";
            """);
        Assert.False(await repository.CompleteServerMockResultAsync(finalPending,digest));
        await fixture.Sql(fixture.MigrationConnection,$"""
            REVOKE EXECUTE ON FUNCTION {mockFunction} FROM "{fixture.ReaderRole}";
            """);
        Assert.False(await repository.FenceServerAttemptMetadataAsync(finalPending));
        await fixture.Sql(fixture.MigrationConnection,$"""
            REVOKE EXECUTE ON FUNCTION {attemptFunction} FROM "{fixture.ReaderRole}";
            """);
        Assert.Equal(2L,await fixture.SessionEvent(fixture.A,"invalidate",1,sessionEvent));
        Assert.Equal(1,await Invalidations());
        Assert.Equal(AiConsentOutcome.Denied,(await repository.CheckPendingAsync(finalPending,finalGrant.Lifecycle!)).Outcome);
        Assert.Equal(AiConsentOutcome.Denied,(await repository.ClaimExecutionAsync(finalPending)).Outcome);
        Assert.Null(await repository.IssueServerAttemptMetadataAsync(reference,finalGrant.Snapshot.Revision));
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            Assert.Null(await owner.ReadScopeAsync(db,reference,default));
            Assert.Null(await owner.CreateAsync(db,a,fixture.SessionA,Guid.NewGuid()));
            await tx.RollbackAsync();
        }
    }

    private sealed record ConsentTimes(DateTimeOffset OfferedAt,DateTimeOffset GrantedAt);

    private sealed record AttemptMetadata(Guid AttemptId,Guid ConsentRevision);

    private static Task<AttemptMetadata?> Attempt(SocialDbContext db,AiConsentReference reference,
        string action,Guid revision,Guid? attempt) =>
        db.Database.SqlQuery<AttemptMetadata>($"""
            SELECT attempt_id AS "AttemptId",consent_revision AS "ConsentRevision"
            FROM andril_social_ai.operate_self_attempt_metadata(
                {reference.Operation.Actor.UserId},{reference.Operation.Actor.ModuleProfileId},
                {reference.Operation.ConversationId},{reference.Operation.OperationId},
                {reference.SessionEpoch},{reference.ModuleEpoch},{action},{revision},{attempt})
            """).SingleOrDefaultAsync();

    private static PostgresSocialContextualConversationOwnership Authority(Guid subject,Guid session, out SocialContextualSessionAuthority sessions)
    {
        var user = new CurrentUser(subject);
        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim("sub",subject.ToString("D")),
                new Claim("session_id",session.ToString("D")),
                new Claim("exp",DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds()
                    .ToString(System.Globalization.CultureInfo.InvariantCulture))
            },"fixture"))
        };
        sessions = new SocialContextualSessionAuthority(user,new ConfirmedIdentity(subject),
            new FixtureAccessor(context),TimeProvider.System,new ProviderFixture(subject,session));
        return new(user,sessions);
    }

    private sealed class FixtureAccessor(HttpContext context) : IHttpContextAccessor
    { public HttpContext? HttpContext { get; set; } = context; }

    private sealed class CurrentUser(Guid subject) : ICurrentUser
    { public Guid? UserId => subject; public bool IsAuthenticated => true; }

    private sealed class ConfirmedIdentity(Guid subject) : IOnboardingIdentity
    { public bool IsConfirmedFor(Guid candidate) => candidate==subject; }

    private sealed class ProviderFixture(Guid subject,Guid session) : IProviderCurrentSessionReader
    {
        public Task<ProviderCurrentSession> ReadAsync(Guid requestedSubject,Guid requestedSession,CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return Task.FromResult(new ProviderCurrentSession(subject,session,
                requestedSubject==subject && requestedSession==session,DateTimeOffset.UtcNow.AddMinutes(3),"fixture-ownership"));
        }
    }
}

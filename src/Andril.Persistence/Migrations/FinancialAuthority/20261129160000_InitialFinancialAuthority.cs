using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Andril.Persistence.Migrations.FinancialAuthority;

[DbContext(typeof(FinancialAuthorityDbContext))]
[Migration("20261129160000_InitialFinancialAuthority")]
public sealed class InitialFinancialAuthority : Migration
{
    protected override void BuildTargetModel(ModelBuilder modelBuilder) => FinancialAuthorityDbContext.ConfigureModel(modelBuilder);

    protected override void Up(MigrationBuilder b) => b.Sql("""
        CREATE SCHEMA IF NOT EXISTS andril_security_authority;
        REVOKE ALL ON SCHEMA andril_security_authority FROM PUBLIC;
        CREATE TABLE andril_security_authority.sessions (
            session_id uuid PRIMARY KEY CHECK(session_id<>'00000000-0000-0000-0000-000000000000'),
            account_id uuid NOT NULL REFERENCES andril_identity.accounts(id) ON DELETE RESTRICT,
            established_at timestamptz NOT NULL CHECK(isfinite(established_at)),
            expires_at timestamptz CHECK(isfinite(expires_at)),
            revoked_at timestamptz CHECK(isfinite(revoked_at) AND revoked_at>=established_at),
            invalidated_at timestamptz CHECK(isfinite(invalidated_at) AND invalidated_at>=established_at),
            revision bigint NOT NULL CHECK(revision>0),
            provider_observed_at timestamptz NOT NULL CHECK(isfinite(provider_observed_at)),
            provider_checkpoint varchar(160) NOT NULL CHECK(length(btrim(provider_checkpoint))>0),
            CHECK(revoked_at IS NOT NULL OR invalidated_at IS NOT NULL OR (expires_at IS NOT NULL AND expires_at>established_at)),
            UNIQUE(account_id,session_id));
        CREATE TABLE andril_security_authority.wallet_read_eligibility (
            account_id uuid PRIMARY KEY REFERENCES andril_identity.accounts(id) ON DELETE RESTRICT,
            wallet_read_allowed boolean NOT NULL,
            revision bigint NOT NULL CHECK(revision>0),
            changed_at timestamptz NOT NULL CHECK(isfinite(changed_at)),
            decision_reference varchar(160) NOT NULL CHECK(length(btrim(decision_reference))>0));
        CREATE TABLE andril_security_authority.change_audit (
            event_id uuid PRIMARY KEY CHECK(event_id<>'00000000-0000-0000-0000-000000000000'),
            account_id uuid NOT NULL REFERENCES andril_identity.accounts(id) ON DELETE RESTRICT,
            source_kind varchar(16) NOT NULL CHECK(source_kind IN ('session','eligibility')),
            aggregate_id uuid NOT NULL CHECK(aggregate_id<>'00000000-0000-0000-0000-000000000000'),
            session_id uuid GENERATED ALWAYS AS (CASE WHEN source_kind='session' THEN aggregate_id ELSE NULL END) STORED,
            previous_revision bigint CHECK(previous_revision>0),
            revision bigint NOT NULL CHECK(revision>0 AND (previous_revision IS NULL OR revision=previous_revision+1)),
            changed_at timestamptz NOT NULL CHECK(isfinite(changed_at)),
            actor_reference varchar(160) NOT NULL CHECK(length(btrim(actor_reference))>0),
            decision_reference varchar(160) NOT NULL CHECK(length(btrim(decision_reference))>0),
            intent jsonb NOT NULL CHECK(jsonb_typeof(intent)='object'),
            CHECK(source_kind<>'eligibility' OR aggregate_id=account_id),
            FOREIGN KEY(account_id,session_id) REFERENCES andril_security_authority.sessions(account_id,session_id) ON DELETE RESTRICT,
            UNIQUE(account_id,source_kind,aggregate_id,revision));
        CREATE INDEX ix_authority_audit_account ON andril_security_authority.change_audit(account_id,changed_at,event_id);
        DO $owner$ DECLARE t text; BEGIN
          FOREACH t IN ARRAY ARRAY['sessions','wallet_read_eligibility','change_audit'] LOOP
            EXECUTE format('ALTER TABLE andril_security_authority.%I ENABLE ROW LEVEL SECURITY',t);
            EXECUTE format('ALTER TABLE andril_security_authority.%I FORCE ROW LEVEL SECURITY',t);
            EXECUTE format('CREATE POLICY authority_owner ON andril_security_authority.%I TO %I USING(true) WITH CHECK(true)',t,current_user);
            EXECUTE format('REVOKE ALL ON andril_security_authority.%I FROM PUBLIC',t);
          END LOOP;
        END $owner$;
        CREATE POLICY authority_owned_session_read ON andril_security_authority.sessions FOR SELECT
          USING(account_id=nullif(current_setting('andril.account',true),'')::uuid AND EXISTS(
            SELECT 1 FROM andril_identity.accounts a WHERE a.id=account_id
              AND a.supabase_user_id=nullif(current_setting('andril.subject',true),'')::uuid));
        CREATE POLICY authority_owned_eligibility_read ON andril_security_authority.wallet_read_eligibility FOR SELECT
          USING(account_id=nullif(current_setting('andril.account',true),'')::uuid AND EXISTS(
            SELECT 1 FROM andril_identity.accounts a WHERE a.id=account_id
              AND a.supabase_user_id=nullif(current_setting('andril.subject',true),'')::uuid));
        """);

    protected override void Down(MigrationBuilder b) => b.Sql("""
        LOCK TABLE andril_security_authority.sessions,andril_security_authority.wallet_read_eligibility,
            andril_security_authority.change_audit IN ACCESS EXCLUSIVE MODE;
        DO $retained$ BEGIN
          IF EXISTS(SELECT 1 FROM andril_security_authority.sessions)
            OR EXISTS(SELECT 1 FROM andril_security_authority.wallet_read_eligibility)
            OR EXISTS(SELECT 1 FROM andril_security_authority.change_audit) THEN
            RAISE EXCEPTION 'Retained authority data prevents downgrade';
          END IF;
        END $retained$;
        DROP TABLE andril_security_authority.change_audit;
        DROP TABLE andril_security_authority.wallet_read_eligibility;
        DROP TABLE andril_security_authority.sessions;
        """);
}

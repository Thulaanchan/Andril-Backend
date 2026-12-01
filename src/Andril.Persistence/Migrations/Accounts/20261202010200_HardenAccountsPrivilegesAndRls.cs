using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Andril.Persistence.Migrations.Accounts;

/// <summary>
/// Reconciles schema/table PUBLIC, anon, and authenticated privilege revocations and installs
/// session-scoped Row Level Security policies across base andril_identity tables without
/// altering lifecycle FORCE RLS behavior or breaking table-owner persistence tests.
/// </summary>
public partial class HardenAccountsPrivilegesAndRls : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            REVOKE ALL ON SCHEMA andril_identity FROM PUBLIC;

            DO $$
            DECLARE
                tbl text;
                role_name text;
                base_tables text[] := ARRAY[
                    'accounts', 'account_language_preferences', 'account_demographics',
                    'account_policy_records', 'account_starter_memberships',
                    'private_module_profiles', 'private_profile_photos',
                    'account_profile_locations', 'profile_additional_photos',
                    'account_privacy_settings', 'admin_permission_grants', 'admin_permission_grant_audit'];
                account_scoped text[] := ARRAY[
                    'account_language_preferences', 'account_demographics',
                    'account_policy_records', 'account_starter_memberships',
                    'private_module_profiles', 'account_profile_locations',
                    'profile_additional_photos', 'account_privacy_settings'];
            BEGIN
                FOREACH tbl IN ARRAY base_tables LOOP
                    EXECUTE format('REVOKE ALL ON TABLE andril_identity.%I FROM PUBLIC', tbl);
                    EXECUTE format('ALTER TABLE andril_identity.%I ENABLE ROW LEVEL SECURITY', tbl);
                    FOREACH role_name IN ARRAY ARRAY['anon', 'authenticated'] LOOP
                        IF EXISTS (SELECT 1 FROM pg_catalog.pg_roles WHERE rolname = role_name) THEN
                            EXECUTE format('REVOKE ALL ON TABLE andril_identity.%I FROM %I', tbl, role_name);
                        END IF;
                    END LOOP;
                END LOOP;

                FOREACH role_name IN ARRAY ARRAY['anon', 'authenticated'] LOOP
                    IF EXISTS (SELECT 1 FROM pg_catalog.pg_roles WHERE rolname = role_name) THEN
                        EXECUTE format('REVOKE ALL ON SCHEMA andril_identity FROM %I', role_name);
                    END IF;
                END LOOP;

                FOREACH tbl IN ARRAY account_scoped LOOP
                    EXECUTE format(
                        'CREATE POLICY identity_session_account_scope ON andril_identity.%I
                         USING (account_id = nullif(current_setting(''andril.account'', true), '''')::uuid)
                         WITH CHECK (account_id = nullif(current_setting(''andril.account'', true), '''')::uuid)',
                        tbl);
                END LOOP;
            END $$;

            CREATE POLICY private_profile_photos_session_scope ON andril_identity.private_profile_photos
                USING (
                    module = current_setting('andril.module', true)
                    AND EXISTS (
                        SELECT 1 FROM andril_identity.private_module_profiles p
                        WHERE p.id = private_profile_photos.profile_id
                          AND p.account_id = nullif(current_setting('andril.account', true), '')::uuid
                          AND p.module = private_profile_photos.module
                    )
                )
                WITH CHECK (
                    module = current_setting('andril.module', true)
                    AND EXISTS (
                        SELECT 1 FROM andril_identity.private_module_profiles p
                        WHERE p.id = private_profile_photos.profile_id
                          AND p.account_id = nullif(current_setting('andril.account', true), '')::uuid
                          AND p.module = private_profile_photos.module
                    )
                );
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DROP POLICY IF EXISTS private_profile_photos_session_scope ON andril_identity.private_profile_photos;

            DO $$
            DECLARE
                tbl text;
                account_scoped text[] := ARRAY[
                    'account_language_preferences', 'account_demographics',
                    'account_policy_records', 'account_starter_memberships',
                    'private_module_profiles', 'account_profile_locations',
                    'profile_additional_photos', 'account_privacy_settings'];
            BEGIN
                FOREACH tbl IN ARRAY account_scoped LOOP
                    EXECUTE format('DROP POLICY IF EXISTS identity_session_account_scope ON andril_identity.%I', tbl);
                END LOOP;
            END $$;
            """);
    }
}

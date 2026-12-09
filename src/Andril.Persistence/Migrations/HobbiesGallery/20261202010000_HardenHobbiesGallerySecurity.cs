using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Andril.Persistence.Migrations.HobbiesGallery;

/// <summary>
/// Hardens schema and table privileges plus owner-scoped Row Level Security
/// across all Hobbies Gallery persistence tables while preserving table-owner
/// migration compatibility.
/// </summary>
public partial class HardenHobbiesGallerySecurity : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            REVOKE ALL ON SCHEMA andril_hobbies FROM PUBLIC;
            REVOKE ALL ON TABLE andril_hobbies."GalleryMedia",
                andril_hobbies."GalleryPreferences",
                andril_hobbies."GalleryUploadOperations" FROM PUBLIC;

            DO $$
            DECLARE
                role_name text;
            BEGIN
                FOREACH role_name IN ARRAY ARRAY['anon', 'authenticated'] LOOP
                    IF EXISTS (SELECT 1 FROM pg_catalog.pg_roles WHERE rolname = role_name) THEN
                        EXECUTE format('REVOKE ALL ON SCHEMA andril_hobbies FROM %I', role_name);
                        EXECUTE format(
                            'REVOKE ALL ON TABLE andril_hobbies."GalleryMedia", andril_hobbies."GalleryPreferences", andril_hobbies."GalleryUploadOperations" FROM %I',
                            role_name);
                    END IF;
                END LOOP;
            END $$;

            ALTER TABLE andril_hobbies."GalleryMedia" ENABLE ROW LEVEL SECURITY;
            ALTER TABLE andril_hobbies."GalleryPreferences" ENABLE ROW LEVEL SECURITY;
            ALTER TABLE andril_hobbies."GalleryUploadOperations" ENABLE ROW LEVEL SECURITY;

            CREATE POLICY gallery_media_owner_scope ON andril_hobbies."GalleryMedia"
                USING (
                    "OwnerModuleProfileId" = nullif(current_setting('andril.hobbies_profile', true), '')::uuid
                    AND "Module" = 'Hobbies'
                )
                WITH CHECK (
                    "OwnerModuleProfileId" = nullif(current_setting('andril.hobbies_profile', true), '')::uuid
                    AND "Module" = 'Hobbies'
                );

            CREATE POLICY gallery_preferences_owner_scope ON andril_hobbies."GalleryPreferences"
                USING ("OwnerModuleProfileId" = nullif(current_setting('andril.hobbies_profile', true), '')::uuid)
                WITH CHECK ("OwnerModuleProfileId" = nullif(current_setting('andril.hobbies_profile', true), '')::uuid);

            CREATE POLICY gallery_upload_ops_owner_scope ON andril_hobbies."GalleryUploadOperations"
                USING (
                    owner_module_profile_id = nullif(current_setting('andril.hobbies_profile', true), '')::uuid
                    AND module = 'Hobbies'
                )
                WITH CHECK (
                    owner_module_profile_id = nullif(current_setting('andril.hobbies_profile', true), '')::uuid
                    AND module = 'Hobbies'
                );
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DROP POLICY IF EXISTS gallery_upload_ops_owner_scope ON andril_hobbies."GalleryUploadOperations";
            DROP POLICY IF EXISTS gallery_preferences_owner_scope ON andril_hobbies."GalleryPreferences";
            DROP POLICY IF EXISTS gallery_media_owner_scope ON andril_hobbies."GalleryMedia";

            ALTER TABLE andril_hobbies."GalleryUploadOperations" DISABLE ROW LEVEL SECURITY;
            ALTER TABLE andril_hobbies."GalleryPreferences" DISABLE ROW LEVEL SECURITY;
            ALTER TABLE andril_hobbies."GalleryMedia" DISABLE ROW LEVEL SECURITY;
            """);
    }
}

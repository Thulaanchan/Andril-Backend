using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Andril.Persistence.Migrations.LearningCatalogue;

[DbContext(typeof(LearningCatalogueDbContext))]
[Migration("20261129120000_LearningVersionedCatalogue")]
public sealed class LearningVersionedCatalogue : Migration
{
    protected override void Up(MigrationBuilder b) => b.Sql("""
        CREATE TABLE andril_learning.skill_catalogue_publications (
            revision uuid PRIMARY KEY CHECK(revision <> '00000000-0000-0000-0000-000000000000'),
            operation_id uuid NOT NULL UNIQUE CHECK(operation_id <> '00000000-0000-0000-0000-000000000000'),
            approval_reference text NOT NULL CHECK(btrim(approval_reference) <> ''));
        CREATE TABLE andril_learning.skill_catalogue_categories (
            revision uuid NOT NULL REFERENCES andril_learning.skill_catalogue_publications(revision),
            id uuid NOT NULL CHECK(id <> '00000000-0000-0000-0000-000000000000'),
            name text NOT NULL CHECK(btrim(name) <> ''), PRIMARY KEY(revision,id));
        CREATE TABLE andril_learning.skill_catalogue_skills (
            revision uuid NOT NULL, id uuid NOT NULL CHECK(id <> '00000000-0000-0000-0000-000000000000'),
            category_id uuid NOT NULL, name text NOT NULL CHECK(btrim(name) <> ''),
            approved boolean NOT NULL, status integer NOT NULL CHECK(status IN (1,2,3,4)),
            PRIMARY KEY(revision,id), FOREIGN KEY(revision,category_id)
                REFERENCES andril_learning.skill_catalogue_categories(revision,id));
        CREATE TABLE andril_learning.skill_catalogue_head (
            id integer PRIMARY KEY CHECK(id=1), revision uuid REFERENCES andril_learning.skill_catalogue_publications(revision));
        INSERT INTO andril_learning.skill_catalogue_head(id,revision) VALUES(1,NULL);
        -- No production skills, categories or publication are seeded. Null is unavailable, not an empty approved catalogue.
        DO $ddl$ DECLARE t text; BEGIN
            FOREACH t IN ARRAY ARRAY['skill_catalogue_publications','skill_catalogue_categories','skill_catalogue_skills','skill_catalogue_head'] LOOP
                EXECUTE format('ALTER TABLE andril_learning.%I ENABLE ROW LEVEL SECURITY',t);
                EXECUTE format('ALTER TABLE andril_learning.%I FORCE ROW LEVEL SECURITY',t);
                EXECUTE format('REVOKE ALL ON andril_learning.%I FROM PUBLIC',t);
                EXECUTE format('CREATE POLICY catalogue_trusted_owner ON andril_learning.%I TO %I USING(true) WITH CHECK(true)',t,current_user);
                EXECUTE format('CREATE POLICY catalogue_learning_reader ON andril_learning.%I FOR SELECT USING(current_setting(''andril.module'',true)=''learning'' AND nullif(current_setting(''andril.account'',true),'''') IS NOT NULL)',t);
            END LOOP;
        END $ddl$;
        -- Narrow resource fence: callers get no UPDATE grant merely to lock the current revision.
        -- SERIALIZABLE detects a head changed after the caller's M2 snapshot; publication waits
        -- for authorized read/commit release once this row lock has been taken.
        CREATE FUNCTION andril_learning.lock_current_catalogue() RETURNS uuid
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE result uuid; BEGIN
            IF current_setting('andril.module',true) IS DISTINCT FROM 'learning'
                OR nullif(current_setting('andril.account',true),'') IS NULL THEN RETURN NULL; END IF;
            SELECT revision INTO result FROM andril_learning.skill_catalogue_head WHERE id=1 FOR SHARE;
            RETURN result;
        END $f$;
        REVOKE ALL ON FUNCTION andril_learning.lock_current_catalogue() FROM PUBLIC;
        """);
    protected override void Down(MigrationBuilder b) => b.Sql("""
        DROP FUNCTION andril_learning.lock_current_catalogue();
        DROP TABLE andril_learning.skill_catalogue_head;
        DROP TABLE andril_learning.skill_catalogue_skills;
        DROP TABLE andril_learning.skill_catalogue_categories;
        DROP TABLE andril_learning.skill_catalogue_publications;
        """);
    protected override void BuildTargetModel(ModelBuilder b) => LearningCatalogueSnapshot.Configure(b);
}

[DbContext(typeof(LearningCatalogueDbContext))]
internal sealed class LearningCatalogueModelSnapshot : ModelSnapshot
{
    protected override void BuildModel(ModelBuilder b) => LearningCatalogueSnapshot.Configure(b);
}

internal static class LearningCatalogueSnapshot
{
    // Frozen model, independent of runtime configuration so pending-model changes remain detectable.
    internal static void Configure(ModelBuilder b)
    {
        b.HasAnnotation("ProductVersion", "10.0.13").HasAnnotation("Relational:MaxIdentifierLength",63);
        b.UseIdentityByDefaultColumns(); b.HasDefaultSchema("andril_learning");
        const string prefix = "Andril.Persistence.DbContexts.";
        b.Entity(prefix+"CataloguePublicationRow",e => {
            e.Property<Guid>("Revision").HasColumnType("uuid").HasColumnName("revision");
            e.Property<Guid>("OperationId").HasColumnType("uuid").HasColumnName("operation_id");
            e.Property<string>("ApprovalReference").IsRequired().HasColumnType("text").HasColumnName("approval_reference");
            e.HasKey("Revision"); e.HasIndex("OperationId").IsUnique(); e.ToTable("skill_catalogue_publications","andril_learning"); });
        b.Entity(prefix+"CatalogueCategoryRow",e => {
            e.Property<Guid>("Revision").HasColumnType("uuid").HasColumnName("revision"); e.Property<Guid>("Id").HasColumnType("uuid").HasColumnName("id");
            e.Property<string>("Name").IsRequired().HasColumnType("text").HasColumnName("name"); e.HasKey("Revision","Id"); e.ToTable("skill_catalogue_categories","andril_learning");
            e.HasOne(prefix+"CataloguePublicationRow").WithMany().HasForeignKey("Revision").OnDelete(DeleteBehavior.Restrict).IsRequired(); });
        b.Entity(prefix+"CatalogueSkillRow",e => {
            e.Property<Guid>("Revision").HasColumnType("uuid").HasColumnName("revision"); e.Property<Guid>("Id").HasColumnType("uuid").HasColumnName("id");
            e.Property<Guid>("CategoryId").HasColumnType("uuid").HasColumnName("category_id"); e.Property<string>("Name").IsRequired().HasColumnType("text").HasColumnName("name");
            e.Property<bool>("Approved").HasColumnType("boolean").HasColumnName("approved"); e.Property<int>("Status").HasColumnType("integer").HasColumnName("status");
            e.HasKey("Revision","Id"); e.HasIndex("Revision","CategoryId"); e.ToTable("skill_catalogue_skills","andril_learning");
            e.HasOne(prefix+"CatalogueCategoryRow").WithMany().HasForeignKey("Revision","CategoryId").OnDelete(DeleteBehavior.Restrict).IsRequired(); });
        b.Entity(prefix+"CatalogueHeadRow",e => {
            e.Property<int>("Id").ValueGeneratedNever().HasColumnType("integer").HasColumnName("id"); e.Property<Guid?>("Revision").HasColumnType("uuid").HasColumnName("revision");
            e.HasKey("Id"); e.HasIndex("Revision"); e.ToTable("skill_catalogue_head","andril_learning");
            e.HasOne(prefix+"CataloguePublicationRow").WithMany().HasForeignKey("Revision").OnDelete(DeleteBehavior.Restrict); });
    }
}

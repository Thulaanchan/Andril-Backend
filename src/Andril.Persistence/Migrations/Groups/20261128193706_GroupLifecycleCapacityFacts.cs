using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Andril.Persistence.Migrations.Groups;

// SQL-only, model-neutral read boundary. No new lifecycle permission or runtime
// grant. The coordinator still needs separately accepted restoration authority.
[DbContext(typeof(GroupsDbContext))]
[Migration("20261128193706_GroupLifecycleCapacityFacts")]
public sealed class GroupLifecycleCapacityFacts : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("""
            CREATE FUNCTION andril_groups.read_lifecycle_capacity(actor uuid, source_module text, target_id uuid)
            RETURNS TABLE(creator_profile_id uuid, owner_eligible boolean, entitlement integer,
                active_created_count bigint, active_member_count bigint, capacity integer, educator_eligible boolean)
            LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path = pg_catalog AS $function$
            DECLARE creator uuid;
            DECLARE tier integer;
            BEGIN
                PERFORM andril_groups.lock_group_operations();
                IF (source_module IN ('learning','hobbies','social')) IS NOT TRUE
                    OR andril_groups.owns_current_profile(actor, source_module) IS NOT TRUE THEN
                    RAISE EXCEPTION 'Group lifecycle facts denied' USING ERRCODE = 'AG403';
                END IF;
                SELECT g.creator_profile_id INTO creator FROM andril_groups.groups g
                    WHERE g.id=target_id AND g.module=source_module AND g.creator_profile_id=actor FOR SHARE;
                IF NOT FOUND THEN RAISE EXCEPTION 'Group lifecycle facts denied' USING ERRCODE = 'AG403'; END IF;
                tier := andril_groups.creator_entitlement(creator, source_module);
                RETURN QUERY SELECT creator, andril_groups.actor_standing(creator, source_module), tier,
                    (SELECT count(*) FROM andril_groups.groups g
                        WHERE g.creator_profile_id=creator AND g.module=source_module AND g.is_active),
                    (SELECT count(*) FROM andril_groups.memberships m
                        WHERE m.group_id=target_id AND m.module=source_module AND m.departed_at_utc IS NULL),
                    andril_groups.group_capacity(creator, source_module),
                    (source_module <> 'learning' OR EXISTS (
                        SELECT FROM andril_groups.classroom_host_grants h WHERE h.profile_id=creator AND h.module='learning'));
            END;
            $function$;
            REVOKE ALL ON FUNCTION andril_groups.read_lifecycle_capacity(uuid,text,uuid) FROM PUBLIC;
            """);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("DROP FUNCTION andril_groups.read_lifecycle_capacity(uuid,text,uuid);");
}

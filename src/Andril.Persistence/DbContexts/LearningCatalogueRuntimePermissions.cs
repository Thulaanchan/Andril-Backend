using Npgsql;

namespace Andril.Persistence.DbContexts;

/// <summary>Operator-reviewed M2/M6 migration/grant preparation, never executed by startup.</summary>
public static class LearningCatalogueRuntimePermissions
{
    public static string ReadSql(string role)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(role); using var q=new NpgsqlCommandBuilder(); var r=q.QuoteIdentifier(role);
        return $"""
            GRANT USAGE ON SCHEMA andril_learning TO {r};
            GRANT SELECT ON andril_learning.skill_catalogue_head,andril_learning.skill_catalogue_publications,
                andril_learning.skill_catalogue_categories,andril_learning.skill_catalogue_skills TO {r};
            GRANT EXECUTE ON FUNCTION andril_learning.lock_cv_owner(uuid,uuid),andril_learning.scope_visible(uuid,text) TO {r};
            GRANT EXECUTE ON FUNCTION andril_learning.lock_current_catalogue() TO {r};
            """;
    }
    // No runtime curation grant: M6 must bind the real administrator capability and coordinated
    // authority to a separately reviewed publisher role. Ordinary readers cannot curate.
    public static string SetupMutationSql(string role)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(role);using var q=new NpgsqlCommandBuilder();var r=q.QuoteIdentifier(role);
        return ReadSql(role)+LearningSetupReadRuntimePermissions.GrantSql(role)+$"""
            GRANT SELECT,INSERT ON andril_learning.learning_mutation_receipts TO {r};
            GRANT INSERT,DELETE ON andril_learning.learning_skill_selections,andril_learning.learning_personal_goals TO {r};
            GRANT UPDATE(text) ON andril_learning.learning_personal_goals TO {r};
            GRANT EXECUTE ON FUNCTION andril_learning.lock_profile_revision(uuid,uuid) TO {r};
            """;
    }
}

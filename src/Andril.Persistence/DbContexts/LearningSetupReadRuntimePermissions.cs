using Npgsql;

namespace Andril.Persistence.DbContexts;

/// <summary>Deployment-time read-only role provisioning, never startup SQL or catalogue authority.</summary>
public static class LearningSetupReadRuntimePermissions
{
    public static string GrantSql(string role)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(role);using var quoting=new NpgsqlCommandBuilder();var name=quoting.QuoteIdentifier(role);
        return $"""
            GRANT USAGE ON SCHEMA andril_learning TO {name};
            GRANT SELECT ON andril_learning.learning_profile_revisions,andril_learning.learning_skill_selections,andril_learning.learning_personal_goals TO {name};
            GRANT EXECUTE ON FUNCTION andril_learning.scope_visible(uuid,text),andril_learning.lock_cv_owner(uuid,uuid) TO {name};
            """;
    }
}

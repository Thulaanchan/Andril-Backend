using Npgsql;

namespace Andril.Persistence.DbContexts;

/// <summary>Operator-reviewed SQL only. No startup grants, writes, cleanup or dispatch access.</summary>
public static class LearningAiHistoryRuntimePermissions
{
    public static string GrantSql(string role)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(role);
        using var quoting = new NpgsqlCommandBuilder(); var name = quoting.QuoteIdentifier(role);
        return $"""
            GRANT USAGE ON SCHEMA andril_learning,andril_ai TO {name};
            GRANT SELECT ON andril_ai.conversations,andril_ai.messages TO {name};
            GRANT EXECUTE ON FUNCTION andril_learning.scope_visible(uuid,text),andril_learning.lock_cv_owner(uuid,uuid) TO {name};
            """;
    }
}

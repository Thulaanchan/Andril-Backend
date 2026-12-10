using Npgsql;

namespace Andril.API.Authorization.Admin;

internal static class AdminRuntimeDatabaseRole
{
    internal static async Task BindAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        IConfiguration configuration, CancellationToken cancellationToken)
    {
        var role = configuration["Admin:Runtime:RuntimeRole"]?.Trim();
        // Existing controlled hosts can supply a dedicated login directly.
        if (string.IsNullOrEmpty(role))
        {
            if (configuration.GetValue<bool>("Admin:Runtime:Enabled"))
                throw new InvalidOperationException("Restricted Admin database role is required.");
            return;
        }

        await using var bind = new NpgsqlCommand("SELECT set_config('role', @role, true)", connection, transaction);
        bind.Parameters.AddWithValue("role", role);
        await bind.ExecuteNonQueryAsync(cancellationToken);
    }
}

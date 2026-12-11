using System;

namespace Andril.API.Authorization.Admin;

/// <summary>
/// One-time secure superadmin CLI bootstrap entrypoint implementing DEC-M6-ADM-01.
/// Requires an out-of-band master secret environment variable.
/// Static migration seeds are strictly rejected.
/// </summary>
public static class SuperadminBootstrapTool
{
    public const string MasterSecretEnvVar = "ANDRIL_BOOTSTRAP_MASTER_SECRET";
    public const string BootstrapConnectionEnvVar = "ANDRIL_BOOTSTRAP_DB_CONNECTION";
    public const string BootstrapSubjectEnvVar = "ANDRIL_BOOTSTRAP_SUBJECT_ID";
    public const string BootstrapAccountEnvVar = "ANDRIL_BOOTSTRAP_ACCOUNT_ID";

    public static int Execute(string[] args)
    {
        var secret = Environment.GetEnvironmentVariable(MasterSecretEnvVar);
        if (string.IsNullOrWhiteSpace(secret) || secret.Length < 32)
        {
            Console.Error.WriteLine($"Bootstrap error: {MasterSecretEnvVar} environment variable must be set with at least 32 characters.");
            return 1;
        }

        if (args.Contains("--apply", StringComparer.Ordinal))
        {
            var connection = Environment.GetEnvironmentVariable(BootstrapConnectionEnvVar);
            var rawSubject = Environment.GetEnvironmentVariable(BootstrapSubjectEnvVar);
            if (!Guid.TryParse(rawSubject, out var subject) || subject == Guid.Empty)
            {
                Console.Error.WriteLine($"Bootstrap error: {BootstrapSubjectEnvVar} must be a valid non-empty UUID of an existing active account.");
                return 1;
            }
            Guid? account = null;
            if (Environment.GetEnvironmentVariable(BootstrapAccountEnvVar) is { } rawAccount)
            {
                if (!Guid.TryParse(rawAccount, out var parsedAccount) || parsedAccount == Guid.Empty)
                {
                    Console.Error.WriteLine($"Bootstrap error: {BootstrapAccountEnvVar} must be a valid non-empty account UUID.");
                    return 1;
                }
                account = parsedAccount;
            }

            var result = AdminBootstrapService.BootstrapFirstOperatorAsync(
                connection ?? "",
                Guid.NewGuid(),
                subject,
                DateTimeOffset.UtcNow.AddDays(1), targetAccount: account).GetAwaiter().GetResult();

            if (result is not (AdminGrantMutationResult.Applied or AdminGrantMutationResult.Replayed))
            {
                Console.Error.WriteLine($"Bootstrap error: failed with outcome {result}.");
                return 1;
            }

            Console.WriteLine($"=== ANDRIL FIRST OPERATOR BOOTSTRAP {result.ToString().ToUpperInvariant()} ===");
            Console.WriteLine($"Subject ID: {subject:D}");
            return 0;
        }

        Console.WriteLine("=== ANDRIL SUPERADMIN BOOTSTRAP (DRY RUN) ===");
        Console.WriteLine("No administrator grants or MFA material were created.");
        Console.WriteLine($"To provision the first operator, re-run with --apply and configure:");
        Console.WriteLine($"  {BootstrapConnectionEnvVar}");
        Console.WriteLine($"  {BootstrapSubjectEnvVar} (existing active account UUID)");
        Console.WriteLine($"Optional: {BootstrapAccountEnvVar}");
        Console.WriteLine("MFA enrollment remains part of the secure apply workflow; seeds are never printed.");
        Console.WriteLine("==============================================");

        return 0;
    }
}

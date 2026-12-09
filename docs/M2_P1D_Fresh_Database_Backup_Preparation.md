# M2-P1D — Fresh Full Database Backup Preparation

## Status and scope

This is an operator-run preparation. No backup, restore, hosted migration, Supabase setting change, or database connection was run while preparing it.

The live Data API check supplied for this review found `andril_identity` not exposed, with `public` and `graphql_public` exposed. No exposure configuration was changed. Data API exposure is separate from direct PostgreSQL backup access.

The supplied live Accounts history confirms 7 deployed migrations. The repository contains 14 Accounts migration source files. The dump will preserve the history rows that are actually in the database at dump time. Migration source files remain in Git; they are not packaged as source code by `pg_dump`. The count difference does not authorize applying migrations.

Repository inspection found no existing backup or restore script and no `PGHOSTADDR` reference in this checkout. The procedures below add an explicit backup script and a guarded, local-only restore script. The restore script removes all inherited `PG*` variables before any database connection, including `PGHOSTADDR`, `PGHOST`, `PGSERVICE`, and `PGSERVICEFILE`, then passes the destination host, port, user, and database explicitly. It accepts only literal loopback addresses and a newly created test database name. It never drops a database. A tunnel or proxy to a hosted database is not an acceptable local restore target.

## Artifacts prepared

- [Backup-AndrilDev.ps1](../scripts/database/Backup-AndrilDev.ps1) — preflight-only unless the operator explicitly supplies `-CreateBackup`; uses a PostgreSQL 17 client, TLS hostname verification, a hidden interactive password prompt, an unfiltered custom-format archive, a SHA-256 sidecar, a TOC listing, an Accounts migration-history inventory, and a credential-free manifest. It refuses output paths inside the repository.
- [Restore-AndrilBackup.Local.ps1](../scripts/database/Restore-AndrilBackup.Local.ps1) — archive/hash validation by default. A restore requires three explicit switches, creates a new local test database from `template0`, restores with `--single-transaction`, `--exit-on-error`, `--no-owner`, and `--no-privileges`, then checks the Accounts migration history. It has no hosted-target mode and no automatic cleanup/drop path.
- `.gitignore` — excludes PostgreSQL password/service files and dump artifacts as a second safeguard. Store all backup files outside this repository regardless.

## What the database archive covers

The backup uses ordinary, unfiltered `pg_dump -Fc` against the single `andril_dev` database. It requests no schema/table filters and no data exclusions. The archive is intended to contain every non-system database schema and object visible to the authorized dump role, including application schema definitions, table data, large objects, sequences, extension declarations, and deployed EF migration-history tables such as `andril_identity."__EFMigrationsHistory"`.

The database role must be able to read every required application object. Review all `pg_dump` warnings and the generated TOC; exit code zero alone does not prove completeness. Do not solve missing access by granting broad privileges without a separate review. A normal `pg_dump` backs up one database, not cluster-global role definitions, tablespaces, or the entire Supabase service. Database ownership, database-level settings, role definitions/memberships, grants, and extension binaries need their own recovery plan.

The archive is not a physical snapshot and does not include migration source code. Record the repository revision alongside the backup through the normal release evidence; do not place credentials in the manifest or Git.

## Supabase recovery boundaries

- **Auth:** Supabase stores Auth records in the database `auth` schema, but Auth is also a managed service. Do not assume that a logical database archive alone recreates provider configuration, secrets, project API keys, JWT/signing keys, templates, URLs, or token validity. Supabase's documented CLI dump flow excludes platform-managed schemas by default; its migration guidance treats `auth`/`storage` customizations and role restoration separately. Confirm the approved recovery path for Auth records before using the archive for a hosted project restore. New signing keys can invalidate existing tokens.
- **Storage:** Database tables hold bucket/object metadata, while file bytes are held by Supabase Storage's object store. A `pg_dump` cannot recover the file bytes. Maintain and verify a separate object export/backup, including private objects, keys, bucket configuration, and a reconciliation plan for database metadata versus object contents.
- **Roles and grants:** `pg_dump` does not create cluster-global roles or save role passwords. Supabase daily backups also omit custom-role passwords. Recreate only reviewed application roles, memberships, ownership, grants, and RLS policies using the approved provisioning source; reset passwords through a secure channel. Do not put role passwords in SQL, the manifest, a service file, or Git.
- **Other Supabase services/configuration:** Recheck extensions and versions, database webhooks, Realtime publications, Edge Functions, Vault/column-encryption root keys, cron/jobs, project settings, network/SSL settings, integrations, and secrets. These may require separate export, reconfiguration, or a platform-native project restore. A project restore may require enabling extensions and publications again.
- **Managed schemas:** The unfiltered native dump may encounter managed-schema permissions or objects that cannot be recreated on an ordinary PostgreSQL instance. If `pg_dump` reports inaccessible objects, stop and use the Supabase-approved workflow for the relevant managed content. Do not silently exclude application schemas or patch the archive to make it appear complete.

The Supabase CLI's documented migration workflow separates role, schema, and data dumps and describes Auth/Storage, migration history, extensions, encryption keys, and project settings as special recovery concerns. See [Supabase Backup and Restore using the CLI](https://supabase.com/docs/guides/platform/migrating-within-supabase/backup-restore), [Supabase Database Backups](https://supabase.com/docs/guides/platform/backups), and [Supabase Auth architecture](https://supabase.com/docs/guides/auth/architecture). PostgreSQL documents that `pg_dump` covers one database, while cluster-global roles/tablespaces require `pg_dumpall`; custom archives are validated/restored with `pg_restore`. See [PostgreSQL 17 pg_dump](https://www.postgresql.org/docs/17/app-pgdump.html), [pg_dumpall](https://www.postgresql.org/docs/17/app-pg-dumpall.html), and [pg_restore](https://www.postgresql.org/docs/17/app-pgrestore.html).

## Manual backup steps for M2 review

1. Obtain the direct PostgreSQL endpoint, database name, role, port, and CA certificate from the approved `andril-dev` project connection settings. Confirm the database is `andril_dev`; this name is also used by the checked-in local configuration example. Do not use a Data API key, pooler URI with embedded credentials, tunnel, or application runtime role unless it is explicitly approved for a complete dump.
2. Install PostgreSQL 17 client tools (`pg_dump`, `pg_restore`, `psql`, `createdb`) from the official PostgreSQL distribution. This checkout's shell did not find those tools on `PATH` or under `C:\Program Files\PostgreSQL\17\bin`; no tools were installed. Before running, check each with `--version` and confirm major version 17:

   ```powershell
   Get-Command pg_dump.exe, pg_restore.exe, psql.exe, createdb.exe
   pg_dump.exe --version
   pg_restore.exe --version
   psql.exe --version
   createdb.exe --version
   ```

   A client must not be older than the database server.
3. Place the Supabase CA certificate and backup output folder in access-controlled storage outside the repository. Prefer encrypted storage with access limited to the recovery operators. Do not put a password in a command, URI, environment variable, `.env`, service file, manifest, or Git. The script prompts interactively for the database password.
4. In PowerShell, from the repository root, first run the non-writing preflight:

   ```powershell
   pwsh -NoProfile -File .\scripts\database\Backup-AndrilDev.ps1 `
     -DatabaseHost 'db.<approved-project-ref>.supabase.co' `
     -Port 5432 `
     -DatabaseUser 'postgres' `
     -SslRootCert 'E:\ANDRIL-secure\supabase-ca.crt' `
     -OutputDirectory 'E:\ANDRIL-secure\backups'
   ```

   It checks tool versions, certificate/path, and that the output directory is outside the repository. It makes no database connection unless `-CreateBackup` is present.

5. Coordinate a quiet schema-change window so migrations are not being applied while the source inventory and dump are collected. Verify the host and database against the approved project details. Then the operator may run the same command with `-CreateBackup` appended. The script probes the actual database/server version over `sslmode=verify-full`, prompts for the password, records the source Accounts history IDs, and writes the archive and sidecars to the selected external folder. No hosted migration or restore is part of this step.
6. Review the entire `pg_dump` output, especially warnings. Confirm the TOC contains `andril_identity` and all other expected application schemas and migration-history tables. Confirm the Accounts history inventory has the expected 7 deployed rows for this review and compare the exact `migration_id` values with approved deployment evidence. The 14 repository source files are not a claim that 14 migrations are deployed.
7. Preserve the archive, `.sha256`, `.toc.txt`, `.accounts-history.txt`, `.manifest.json`, tool versions, source endpoint identity, timestamp, operator, and review result together in the protected backup location. The manifest intentionally has no password. Copy the archive to the approved separate backup location and verify the SHA-256 again after transfer.

The script generates unique UTC filenames and refuses to overwrite an existing file. `pg_dump -Fc` creates a compressed custom archive; the script runs `pg_restore --list` against that file before publishing it as complete.

## File validation and local recovery-test steps

File validation is local and does not contact a database:

```powershell
Get-FileHash -Algorithm SHA256 'E:\ANDRIL-secure\backups\andril-dev-<timestamp>.pgdump'
Get-Content 'E:\ANDRIL-secure\backups\andril-dev-<timestamp>.pgdump.sha256'
pg_restore --list 'E:\ANDRIL-secure\backups\andril-dev-<timestamp>.pgdump' | Select-Object -First 60
```

Compare the displayed SHA-256 to the sidecar, ensure the archive is non-empty, inspect the manifest for the right database/time/tool version, and review the complete TOC file. Keep archive contents and migration/object names in the restricted recovery location.

For M2 recovery evidence, use an isolated local PostgreSQL 17 or local Supabase-compatible PostgreSQL instance with required extensions installed. Disable network egress and do not mount hosted credentials, API keys, signing keys, or production data services into the test environment. Do not use a hosted connection, connection pooler, SSH tunnel, proxy, or non-loopback target.

1. Select a new test database name with a GUID suffix:

   ```powershell
   $restoreDb = 'andril_restore_test_' + [guid]::NewGuid().ToString('N')
   ```

2. Run the restore script without `-RestoreNow` first. It checks the SHA-256, confirms PostgreSQL 17 client tools, prints the archive TOC, and makes no database connection. Review the TOC and archive provenance.

   ```powershell
   pwsh -NoProfile -File .\scripts\database\Restore-AndrilBackup.Local.ps1 `
     -ArchivePath 'E:\ANDRIL-secure\backups\andril-dev-<timestamp>.pgdump' `
     -DatabaseUser 'postgres' `
     -TargetDatabase $restoreDb
   ```

3. Only after the M2 reviewer accepts the archive and TOC, rerun with `-RestoreNow -ArchiveReviewed -ConfirmDisposableTarget`. The script strips every inherited `PG*` variable, including `PGHOSTADDR` and service-file overrides; accepts only `127.0.0.1` or `::1`; verifies the maintenance connection is loopback, the server is PostgreSQL 17, and the GUID-named target does not exist; creates that database from `template0`; confirms it is fresh; then restores in one transaction without owner/ACL commands. It never uses `--clean`, `--create`, or a drop command. The restore will prompt for the local database password.

   ```powershell
   pwsh -NoProfile -File .\scripts\database\Restore-AndrilBackup.Local.ps1 `
     -ArchivePath 'E:\ANDRIL-secure\backups\andril-dev-<timestamp>.pgdump' `
     -DatabaseUser 'postgres' `
     -TargetDatabase $restoreDb `
     -RestoreNow -ArchiveReviewed -ConfirmDisposableTarget
   ```

4. Retain the restore output and verify the post-restore server address is loopback, the archive's expected application schemas/tables and migration histories exist, and all 7 Accounts migration IDs match the pre-backup inventory. Compare row counts for agreed critical tables, sequences, constraints, indexes, RLS enable/force state, policies, and extension versions. Confirm there were no restore warnings or skipped TOC entries. The script's final query prints the Accounts history. Review role/grant recovery separately because local restore intentionally uses `--no-owner --no-privileges`.
5. Preserve evidence of the exact archive hash, PostgreSQL client/server versions, target database name, restore exit code, verification queries, unresolved differences, and reviewer sign-off. The script intentionally leaves the new local test database in place for review; clean it up only after retaining evidence and confirming its exact GUID name.

## M2 acceptance checklist

- Approved endpoint/database identity confirmed; TLS certificate verification succeeded.
- PostgreSQL 17 client versions recorded; server version recorded.
- Archive is non-empty, SHA-256 sidecar matches, `pg_restore --list` succeeds, and no unexplained `pg_dump` warnings remain.
- All expected application schemas, data, and deployed migration histories appear in the archive; Accounts history is confirmed against the 7 deployed rows.
- A recovery test restored to a fresh local loopback-only PostgreSQL 17 target with no connection redirection and no destructive restore flags.
- Key table counts, migration history, extensions, RLS/policies, indexes/constraints, sequences, and object ownership/grant recovery plan reviewed.
- Supabase Auth, Storage object bytes, role passwords, project settings, encryption keys, publications, webhooks, functions, and other external dependencies have explicit separate recovery owners/evidence.
- Backup artifact and sidecars reside in encrypted, access-controlled storage outside Git; no credentials are present in files or Git.
- No hosted migration or configuration change was performed as part of this preparation.

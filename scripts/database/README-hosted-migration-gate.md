# andril-dev hosted migration gate

**STOP for the older 91/83 package:** remote Develop `0d307047` adds a SocialRuntime migration. The integrated candidate now verifies 20 tracks / 92 source IDs and has 84 pending EF IDs from the eight-ID hosted baseline. Regenerate exact-head manifests, SQL/checksums and rehearsal evidence after an approved release worktree is created. Do not execute the older 91/83 package.

The dedicated runner has a hosted execution path for the reviewed `andril-dev` target only. This document prepares an operator command; it is not authorization to run it. Independent M5 compatibility and M6 security review, an authenticated read-only hosted audit, and a verified backup/restore plan are prerequisites. Do not run the hosted path during local candidate preparation.

The runner pins `aws-1-ap-southeast-2.pooler.supabase.com:5432/postgres` and project reference `natnqhjuxvjizgkaqlhp`. It requires a project-qualified restricted migration login with `NOINHERIT`, no superuser, BYPASSRLS, role/database creation or replication privileges. TLS uses `VerifyFull` with the approved Supabase CA. It checks Windows ACLs on a protected passfile, requires a matching backup manifest and SHA256-verified archive outside Git and synchronized folders, verifies the entire offline and applied migration inventory before the first DDL, and asks the operator to type the exact target. It stops at the first failure and emits only sanitized error categories.

After independent clearance and creation of an approved backup with `Backup-AndrilDev.ps1`, the operator can set these **process-scoped, non-secret paths and gate** in a private PowerShell session:

```powershell
$env:ANDRIL_MIGRATOR_PASSFILE = '<absolute protected passfile path>'
$env:ANDRIL_HOSTED_MIGRATION_BACKUP_MANIFEST = '<absolute verified .pgdump.manifest.json path>'
$env:ANDRIL_ACCEPTED_INPUT_MANIFEST = '<absolute independently accepted deployment-input JSON path>'
$env:ANDRIL_ACCEPTED_INPUT_MANIFEST_SHA256 = '<independently recorded 64-character SHA-256>'
$env:ANDRIL_HOSTED_MIGRATION_EXECUTION_GATE = 'andril-dev/natnqhjuxvjizgkaqlhp/postgres'
dotnet run --project tools/Andril.DatabaseMigrator --no-launch-profile -- --execute-hosted `
  aws-1-ap-southeast-2.pooler.supabase.com 5432 postgres `
  '<restricted-migration-role>.natnqhjuxvjizgkaqlhp' `
  'C:\Users\94752\OneDrive\Desktop\Andril migration documents\prod-ca-2021.crt' `
  scripts/database/install-canonical-entitlements.sql
Remove-Item Env:ANDRIL_MIGRATOR_PASSFILE,Env:ANDRIL_HOSTED_MIGRATION_BACKUP_MANIFEST,Env:ANDRIL_ACCEPTED_INPUT_MANIFEST,Env:ANDRIL_ACCEPTED_INPUT_MANIFEST_SHA256,Env:ANDRIL_HOSTED_MIGRATION_EXECUTION_GATE
```

The passfile password is never placed in a command argument, source file, log, or this document. The backup manifest and archive must have the same stem, and the manifest must name the exact target and PostgreSQL 17 custom archive. The runner does not create roles, a backup, or a restore point. Its preflight does not replace independent catalog, ACL, RLS, default privilege, and TLS review.

The accepted deployment-input manifest is generated from the built runner's `--print-deployment-inputs <canonical-sql-path>` output after the exact integrated 96-ID build pinned to Develop `6ac0926299d6bc42a22932cd0d1eaf992c703546`. M5/M6 must review the manifest and record its SHA-256 separately. The hosted runner checks that digest, all 20 ordered migration ID lists, migration source files, canonical SQL, recovery/provisioning scripts, deployment plan, and compiled runner/persistence assemblies before opening a hosted connection. The release-branch 92-ID local manifest is test evidence only and fails the hosted 96-ID gate. The isolated restore must also pass its security catalog comparison; a backup archive checksum alone is insufficient.

The completed administrator catalog/history audits need not be repeated. No dedicated ANDRIL catalog-reader role exists and none is required for this candidate. The existing P06 runtime procedure in `review-packages/MIG-B05-B06-precommit/Invoke-P06-HostedReadOnly.ps1` uses hidden password entry and read-only transactions for runtime privileges and isolation. Its operator-reported baseline found current hosted B1.1 isolation FAIL. Reuse the recorded results; run the `-PostDeployment` variant only after the reviewed correction and issuer provisioning, then record the actual restricted-role result. Do not use the Supabase-managed BYPASSRLS read-only role.

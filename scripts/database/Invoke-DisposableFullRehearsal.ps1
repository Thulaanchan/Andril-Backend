[CmdletBinding()]
param(
    [switch] $InteractiveProvisioning,
    [switch] $RecoveryDrill,
    [string] $PostgresBin = 'C:\Users\94752\OneDrive\Desktop\Andril-Database\PostgreSQL17\bin'
)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$adminText = $env:ANDRIL_M2_TEST_POSTGRES
if ([string]::IsNullOrWhiteSpace($adminText)) { throw 'Fresh local maintenance connection is required.' }
Add-Type -Path (Join-Path $root 'tools/Andril.DatabaseMigrator/bin/Debug/net10.0/Npgsql.dll')
$adminSettings = [Npgsql.NpgsqlConnectionStringBuilder]::new($adminText)
if ($adminSettings.Host -ne '127.0.0.1' -or $adminSettings.Port -ne 55437 -or
    $adminSettings.Database -ne 'postgres' -or $adminSettings.Username -ne 'andril_rehearsal' -or
    [string]::IsNullOrWhiteSpace($adminSettings.Passfile)) { throw 'Unexpected maintenance target.' }
$suffix = [guid]::NewGuid().ToString('N')
$dbName = "andril_rehearsal_$suffix"
$roleName = "m2_full_$suffix"
$secret = [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(24))
$passfile = Join-Path $env:TEMP "andril-full-$suffix.pgpass"
$createdRole = $false
$createdDb = $false
$createdMessagingRoles = $false
$createdAccountsMigrator = $false
$createdDeploymentRoles = $false
$backupDir = $null
$restoreDb = $null
$admin = [Npgsql.NpgsqlConnection]::new($adminText)
try {
    $admin.Open()
    $verify = [Npgsql.NpgsqlCommand]::new("SELECT inet_server_addr()::text='127.0.0.1/32' AND inet_server_port()=55437 AND current_user='andril_rehearsal' AND current_setting('data_directory') LIKE '%pg17-9722e166-55437'",$admin)
    if ($verify.ExecuteScalar() -ne $true) { throw 'Unexpected isolated PostgreSQL cluster.' }
    $verify.Dispose()
    $createRole = [Npgsql.NpgsqlCommand]::new("CREATE ROLE `"$roleName`" LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT NOBYPASSRLS PASSWORD '$secret'",$admin)
    [void]$createRole.ExecuteNonQuery(); $createRole.Dispose(); $createdRole = $true
    $grant = [Npgsql.NpgsqlCommand]::new("GRANT `"$roleName`" TO andril_rehearsal WITH SET TRUE, INHERIT FALSE",$admin)
    [void]$grant.ExecuteNonQuery(); $grant.Dispose()
    $createDb = [Npgsql.NpgsqlCommand]::new("CREATE DATABASE `"$dbName`" OWNER `"$roleName`" TEMPLATE template0",$admin)
    [void]$createDb.ExecuteNonQuery(); $createDb.Dispose(); $createdDb = $true
    [IO.File]::WriteAllText($passfile,"127.0.0.1:55437:${dbName}:${roleName}:${secret}`n")
    $acl = [Security.AccessControl.FileSecurity]::new()
    $acl.SetAccessRuleProtection($true,$false)
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent().User
    $rule = [Security.AccessControl.FileSystemAccessRule]::new($identity,[Security.AccessControl.FileSystemRights]::FullControl,[Security.AccessControl.AccessControlType]::Allow)
    $acl.AddAccessRule($rule)
    Set-Acl -LiteralPath $passfile -AclObject $acl
    # Match the repository's deployment-role integration fixture: a non-login
    # Accounts owner owns the identity schema before the canonical deployment
    # provisioning script creates the application owner and deployment login.
    $roleCheck = [Npgsql.NpgsqlCommand]::new("SELECT count(*) FROM pg_roles WHERE rolname IN ('andril_accounts_migrator','andril_application_owner','andril_deployment_migrator','andril_chat_runtime','andril_chat_grant_issuer')",$admin)
    if ([long]$roleCheck.ExecuteScalar() -ne 0) { throw 'A canonical rehearsal role already exists; refusing to alter shared role state.' }
    $roleCheck.Dispose()
    $accountsOwner = [Npgsql.NpgsqlCommand]::new('CREATE ROLE andril_accounts_migrator NOLOGIN',$admin)
    [void]$accountsOwner.ExecuteNonQuery(); $accountsOwner.Dispose(); $createdAccountsMigrator = $true
    $verifyAccountsOwner = [Npgsql.NpgsqlCommand]::new("SELECT NOT rolcanlogin AND NOT rolsuper AND NOT rolcreatedb AND NOT rolcreaterole AND NOT rolreplication AND NOT rolbypassrls FROM pg_roles WHERE rolname='andril_accounts_migrator'",$admin)
    if ($verifyAccountsOwner.ExecuteScalar() -ne $true) { throw 'Accounts migrator role attributes differ from the restricted rehearsal fixture.' }
    $verifyAccountsOwner.Dispose()
    $targetSettings = [Npgsql.NpgsqlConnectionStringBuilder]::new($adminText)
    $targetSettings.Database = $dbName
    $target = [Npgsql.NpgsqlConnection]::new($targetSettings.ConnectionString)
    try {
        $target.Open()
        $identitySchema = [Npgsql.NpgsqlCommand]::new('CREATE SCHEMA andril_identity AUTHORIZATION andril_accounts_migrator',$target)
        [void]$identitySchema.ExecuteNonQuery(); $identitySchema.Dispose()
    } finally { $target.Dispose(); $targetSettings.Clear() }

    if ($InteractiveProvisioning) {
        if ([Console]::IsInputRedirected) { throw 'Interactive provisioning requires a private console for password entry.' }
        $psql = Join-Path $PostgresBin 'psql.exe'
        $savedPassfile = $env:PGPASSFILE
        $savedSslMode = $env:PGSSLMODE
        try {
            $env:PGPASSFILE = $adminSettings.Passfile
            $env:PGSSLMODE = 'disable'
            & $psql -X --no-password --set=ON_ERROR_STOP=1 --host 127.0.0.1 --port 55437 `
                --username andril_rehearsal --dbname $dbName `
                --variable "expected_database=$dbName" `
                --file (Join-Path $PSScriptRoot 'provision-deployment-identity.psql')
            if ($LASTEXITCODE -ne 0) { throw 'Canonical deployment identity provisioning failed.' }
            $createdDeploymentRoles = $true
            & $psql -X --no-password --set=ON_ERROR_STOP=1 --host 127.0.0.1 --port 55437 `
                --username andril_rehearsal --dbname $dbName `
                --command '\password andril_deployment_migrator'
            if ($LASTEXITCODE -ne 0) { throw 'Deployment migrator password setup failed.' }
        } finally {
            if ($null -eq $savedPassfile) { Remove-Item Env:PGPASSFILE -ErrorAction SilentlyContinue }
            else { $env:PGPASSFILE = $savedPassfile }
            if ($null -eq $savedSslMode) { Remove-Item Env:PGSSLMODE -ErrorAction SilentlyContinue }
            else { $env:PGSSLMODE = $savedSslMode }
        }
        $deploymentSecure = Read-Host 'Re-enter andril_deployment_migrator password to verify its restricted login' -AsSecureString
        $pointer = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($deploymentSecure)
        try { $deploymentPassword = [Runtime.InteropServices.Marshal]::PtrToStringBSTR($pointer) }
        finally { [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($pointer); $deploymentSecure.Dispose() }
        $escapedDeploymentPassword = $deploymentPassword.Replace('\','\\').Replace(':','\:')
        [IO.File]::AppendAllText($passfile,"127.0.0.1:55437:${dbName}:andril_deployment_migrator:${escapedDeploymentPassword}`n",[Text.UTF8Encoding]::new($false))
        $escapedDeploymentPassword = $null
        $deploymentPassword = $null
    } else {
        throw 'Canonical deployment provisioning requires the supported interactive psql workflow.'
    }

    $runner = Join-Path $root 'tools/Andril.DatabaseMigrator/Andril.DatabaseMigrator.csproj'
    $sql = Join-Path $PSScriptRoot 'install-canonical-entitlements.sql'
    $passes = if ($RecoveryDrill) { 1 } else { 2 }
    $env:ANDRIL_MIGRATOR_PASSFILE = $passfile
    try {
        1..$passes | ForEach-Object {
            $dbName | & dotnet run --project $runner --no-build -- --rehearse-local 55437 $dbName andril_deployment_migrator $sql
            if ($LASTEXITCODE -ne 0) { throw "Canonical runner pass $_ failed." }
        }
    } finally { Remove-Item Env:ANDRIL_MIGRATOR_PASSFILE -ErrorAction SilentlyContinue }
    Write-Output "Canonical restricted-owner runner passes: $passes."

    $roleCheck = [Npgsql.NpgsqlCommand]::new("SELECT count(*) FROM pg_roles WHERE rolname IN ('andril_chat_runtime','andril_chat_grant_issuer')",$admin)
    if ([long]$roleCheck.ExecuteScalar() -ne 0) { throw 'Exact Messaging role names already exist; refusing to alter them.' }
    $roleCheck.Dispose()
    $accountsRole = "m2_accounts_$suffix"
    $accountsCreate = [Npgsql.NpgsqlCommand]::new("CREATE ROLE `"$accountsRole`" LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT NOBYPASSRLS",$admin)
    [void]$accountsCreate.ExecuteNonQuery(); $accountsCreate.Dispose()
    $createdMessagingRoles = $true
    $targetSettings = [Npgsql.NpgsqlConnectionStringBuilder]::new($adminText)
    $targetSettings.Database = $dbName
    $target = [Npgsql.NpgsqlConnection]::new($targetSettings.ConnectionString)
    try {
        $target.Open()
        $catalog = [Npgsql.NpgsqlCommand]::new(@'
SELECT
 (SELECT count(*) FROM pg_namespace WHERE nspname IN
   ('andril_identity','andril_economy','andril_groups','andril_chat','andril_notifications')) = 5
 AND (SELECT count(*) FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace
   WHERE n.nspname LIKE 'andril_%' AND c.relkind='r') > 20
 AND (SELECT count(*) FROM pg_constraint c JOIN pg_namespace n ON n.oid=c.connamespace
   WHERE n.nspname LIKE 'andril_%') > 20
 AND (SELECT count(*) FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace
   WHERE n.nspname LIKE 'andril_%' AND c.relkind='i') > 20
 AND (SELECT count(*) FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace
   WHERE n.nspname='andril_chat' AND c.relname IN
     ('conversations','conversation_participants','messages','message_receipts','call_sessions','call_webhook_events')
     AND c.relrowsecurity AND c.relforcerowsecurity AND c.relowner=$1::regrole) = 6
 AND (SELECT relrowsecurity AND NOT relforcerowsecurity FROM pg_class
   WHERE oid='andril_economy.premium_entitlements'::regclass)
'@,$target)
        [void]$catalog.Parameters.AddWithValue('andril_application_owner')
        if ($catalog.ExecuteScalar() -ne $true) { throw 'Schema, constraint, index, ownership or RLS catalog verification failed.' }
        $catalog.Dispose()
        Write-Output 'Application schemas, tables, constraints, indexes, ownership and RLS verified.'
        if ($InteractiveProvisioning) {
            if ([Console]::IsInputRedirected) { throw 'Interactive provisioning requires a private console for password entry.' }
            $psql = Join-Path $PostgresBin 'psql.exe'
            if (-not (Test-Path -LiteralPath $psql -PathType Leaf)) { throw 'PostgreSQL 17 psql is missing.' }
            $savedPassfile = $env:PGPASSFILE
            $savedSslMode = $env:PGSSLMODE
            try {
                $env:PGPASSFILE = $adminSettings.Passfile
                $env:PGSSLMODE = 'disable'
                & $psql -X --no-password --set=ON_ERROR_STOP=1 --host 127.0.0.1 --port 55437 `
                    --username andril_rehearsal --dbname $dbName `
                    --variable "expected_database=$dbName" `
                    --variable "accounts_runtime_role=$accountsRole" `
                    --file (Join-Path $PSScriptRoot 'provision-messaging-roles.psql')
                if ($LASTEXITCODE -ne 0) { throw 'Interactive psql provisioning failed.' }
            } finally {
                if ($null -eq $savedPassfile) { Remove-Item Env:PGPASSFILE -ErrorAction SilentlyContinue }
                else { $env:PGPASSFILE = $savedPassfile }
                if ($null -eq $savedSslMode) { Remove-Item Env:PGSSLMODE -ErrorAction SilentlyContinue }
                else { $env:PGSSLMODE = $savedSslMode }
            }
            $connect = [Npgsql.NpgsqlCommand]::new("GRANT CONNECT ON DATABASE `"$dbName`" TO andril_chat_runtime, andril_chat_grant_issuer",$admin)
            [void]$connect.ExecuteNonQuery(); $connect.Dispose()
        } else {
            $provision = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'provision-messaging-roles.psql'))
            $provision = $provision.Substring($provision.IndexOf('BEGIN;'))
            $provision = $provision.Replace('\password andril_chat_runtime','').Replace('\password andril_chat_grant_issuer','')
            $provision = $provision.Replace(':"accounts_runtime_role"',"`"$accountsRole`"")
            $apply = [Npgsql.NpgsqlCommand]::new($provision,$target)
            [void]$apply.ExecuteNonQuery(); $apply.Dispose()
        }
        $verifyRoles = [Npgsql.NpgsqlCommand]::new(@'
SELECT
  has_schema_privilege('andril_chat_runtime','andril_chat','USAGE')
  AND has_schema_privilege('andril_chat_grant_issuer','andril_chat','USAGE')
  AND has_function_privilege('andril_chat_grant_issuer','andril_chat.issue_operation_grant(text,uuid,uuid,text,uuid,uuid,uuid,text,text,uuid,integer,bigint)','EXECUTE')
  AND NOT has_function_privilege('andril_chat_runtime','andril_chat.issue_operation_grant(text,uuid,uuid,text,uuid,uuid,uuid,text,text,uuid,integer,bigint)','EXECUTE')
  AND NOT has_function_privilege('andril_chat_grant_issuer','andril_chat.append_message(uuid,uuid,text,uuid,uuid,text,text,timestamptz)','EXECUTE')
  AND has_function_privilege('andril_chat_runtime','andril_chat.append_message(uuid,uuid,text,uuid,uuid,text,text,timestamptz)','EXECUTE')
  AND NOT has_table_privilege('andril_chat_runtime','andril_chat.messages','SELECT')
  AND NOT has_table_privilege('andril_chat_grant_issuer','andril_chat.operation_grants','INSERT')
  AND NOT has_function_privilege($1,'andril_chat.issue_operation_grant(text,uuid,uuid,text,uuid,uuid,uuid,text,text,uuid,integer,bigint)','EXECUTE')
  AND (SELECT count(*) FROM pg_roles WHERE rolname IN ('andril_chat_runtime','andril_chat_grant_issuer')
       AND NOT rolsuper AND NOT rolbypassrls AND NOT rolcreatedb AND NOT rolcreaterole
       AND NOT rolreplication AND NOT rolinherit) = 2
  AND NOT EXISTS (SELECT 1 FROM pg_auth_members m JOIN pg_roles r ON r.oid=m.member
       WHERE r.rolname IN ('andril_chat_runtime','andril_chat_grant_issuer'))
'@,$target)
        [void]$verifyRoles.Parameters.AddWithValue($accountsRole)
        if ($verifyRoles.ExecuteScalar() -ne $true) { throw 'Messaging role privilege verification failed.' }
        $verifyRoles.Dispose()
        Write-Output 'Disposable exact-name Messaging SQL grants verified.'
        if ($InteractiveProvisioning) {
            foreach ($role in @('andril_chat_runtime','andril_chat_grant_issuer')) {
                $secure = Read-Host "Re-enter $role password to verify its restricted login" -AsSecureString
                $pointer = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($secure)
                try { $rolePassword = [Runtime.InteropServices.Marshal]::PtrToStringBSTR($pointer) }
                finally { [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($pointer); $secure.Dispose() }
                $settings = [Npgsql.NpgsqlConnectionStringBuilder]::new()
                $settings.Host='127.0.0.1'; $settings.Port=55437; $settings.Database=$dbName
                $settings.Username=$role; $settings.Password=$rolePassword
                $settings.SslMode=[Npgsql.SslMode]::Disable; $settings.Pooling=$false
                $rolePassword = $null
                $login = [Npgsql.NpgsqlConnection]::new($settings.ConnectionString)
                try {
                    $login.Open()
                    $identityCheck = [Npgsql.NpgsqlCommand]::new('SELECT current_user',$login)
                    if ($identityCheck.ExecuteScalar() -cne $role) { throw 'Role password login identity mismatch.' }
                    $identityCheck.Dispose()
                    $deniedSql = if ($role -eq 'andril_chat_runtime') {
                        @('SELECT count(*) FROM andril_chat.messages',
                          'SELECT andril_chat.issue_operation_grant(NULL::text,NULL::uuid,NULL::uuid,NULL::text,NULL::uuid,NULL::uuid,NULL::uuid,NULL::text,NULL::text,NULL::uuid,NULL::integer,NULL::bigint)')
                    } else { @('SELECT count(*) FROM andril_chat.operation_grants') }
                    foreach ($sql in $deniedSql) {
                        $denied = [Npgsql.NpgsqlCommand]::new($sql,$login)
                        try {
                            [void]$denied.ExecuteScalar()
                            throw 'Unauthorized Chat operation succeeded.'
                        } catch [Npgsql.PostgresException] {
                            if ($_.Exception.SqlState -ne '42501') { throw }
                        } finally { $denied.Dispose() }
                    }
                } finally { $login.Dispose(); $settings.Clear() }
            }
            Write-Output 'Interactive psql passwords, distinct logins, grant issuance denial and direct table denial verified.'
        }
    } finally { $target.Dispose() }
    if ($RecoveryDrill) {
        # Seed one synthetic call to make the restored Messaging policy observable.
        $testConversation = [guid]::NewGuid(); $testCall = [guid]::NewGuid()
        $testSubject = [guid]::NewGuid(); $testAccount = [guid]::NewGuid()
        $testCaller = [guid]::NewGuid(); $testCallee = [guid]::NewGuid()
        $seedSettings = [Npgsql.NpgsqlConnectionStringBuilder]::new($adminText)
        $seedSettings.Database = $dbName
        $seed = [Npgsql.NpgsqlConnection]::new($seedSettings.ConnectionString)
        try {
            $seed.Open()
            $seedSql = [Npgsql.NpgsqlCommand]::new(@'
INSERT INTO andril_chat.conversations(module,conversation_id) VALUES ('social',@conversation);
INSERT INTO andril_chat.conversation_participants(module,conversation_id,module_profile_id)
VALUES ('social',@conversation,@caller),('social',@conversation,@callee);
INSERT INTO andril_chat.call_sessions(call_id,module,conversation_id,call_type,room_name,
    caller_subject_id,caller_profile_id,callee_profile_id,status,version,created_at_utc,updated_at_utc)
VALUES (@call,'social',@conversation,'audio',@room,@subject,@caller,@callee,'ringing',1,clock_timestamp(),clock_timestamp());
'@,$seed)
            [void]$seedSql.Parameters.AddWithValue('conversation',$testConversation)
            [void]$seedSql.Parameters.AddWithValue('call',$testCall)
            [void]$seedSql.Parameters.AddWithValue('room',"recovery-$suffix")
            [void]$seedSql.Parameters.AddWithValue('subject',$testSubject)
            [void]$seedSql.Parameters.AddWithValue('caller',$testCaller)
            [void]$seedSql.Parameters.AddWithValue('callee',$testCallee)
            [void]$seedSql.ExecuteNonQuery(); $seedSql.Dispose()
        } finally { $seed.Dispose(); $seedSettings.Clear() }
        $backupRoot = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'AndrilRehearsal\ReleaseVerification-Backups'
        $backupDir = Join-Path $backupRoot $suffix
        [void][IO.Directory]::CreateDirectory($backupDir)
        $backupAcl = [Security.AccessControl.DirectorySecurity]::new()
        $backupAcl.SetAccessRuleProtection($true,$false)
        $backupAcl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new(
            [Security.Principal.WindowsIdentity]::GetCurrent().User,
            [Security.AccessControl.FileSystemRights]::FullControl,
            [Security.AccessControl.InheritanceFlags]::ContainerInherit -bor [Security.AccessControl.InheritanceFlags]::ObjectInherit,
            [Security.AccessControl.PropagationFlags]::None,
            [Security.AccessControl.AccessControlType]::Allow))
        Set-Acl -LiteralPath $backupDir -AclObject $backupAcl
        $clientPath = Join-Path $PostgresBin 'pg_dump.exe'
        if (-not (Test-Path -LiteralPath $clientPath -PathType Leaf)) { throw 'PostgreSQL 17 backup client is missing.' }
        $savedPath = $env:PATH
        try {
            $env:PATH = "$PostgresBin;$savedPath"
            & (Join-Path $PSScriptRoot 'Backup-AndrilDev.ps1') -DatabaseName $dbName `
                -DatabaseHost 127.0.0.1 -Port 55437 -DatabaseUser andril_rehearsal `
                -SslRootCert 'C:\Users\94752\OneDrive\Desktop\Andril migration documents\prod-ca-2021.crt' `
                -OutputDirectory $backupDir -Passfile $adminSettings.Passfile -LocalTest -CreateBackup
            $archive = @(Get-ChildItem -LiteralPath $backupDir -Filter '*.pgdump' -File)
            if ($archive.Count -ne 1) { throw 'Local backup archive was not produced exactly once.' }
            $restoreDb = "andril_restore_test_$suffix"
            & (Join-Path $PSScriptRoot 'Restore-AndrilBackup.Local.ps1') -ArchivePath $archive[0].FullName `
                -DatabaseUser andril_rehearsal -TargetDatabase $restoreDb -TargetHost 127.0.0.1 `
                -Port 55437 -Passfile $adminSettings.Passfile -RestoreNow -ArchiveReviewed -ConfirmDisposableTarget
            $restoredSettings = [Npgsql.NpgsqlConnectionStringBuilder]::new($adminText)
            $restoredSettings.Database = $restoreDb
            $restoredSettings.Pooling = $false
            $runtime = [Npgsql.NpgsqlConnection]::new($restoredSettings.ConnectionString)
            $issuer = [Npgsql.NpgsqlConnection]::new($restoredSettings.ConnectionString)
            try {
                $runtime.Open(); $issuer.Open()
                [void]([Npgsql.NpgsqlCommand]::new('SET SESSION AUTHORIZATION andril_chat_runtime',$runtime)).ExecuteNonQuery()
                [void]([Npgsql.NpgsqlCommand]::new('SET SESSION AUTHORIZATION andril_chat_grant_issuer',$issuer)).ExecuteNonQuery()
                $runtimeTx = $runtime.BeginTransaction()
                try {
                    $scope = [Npgsql.NpgsqlCommand]::new('SELECT pg_backend_pid(),txid_current()',$runtime,$runtimeTx)
                    $reader = $scope.ExecuteReader(); [void]$reader.Read()
                    $backendPid = $reader.GetInt32(0); $transactionId = $reader.GetInt64(1)
                    $reader.Dispose(); $scope.Dispose()
                    $denied = [Npgsql.NpgsqlCommand]::new('SELECT andril_chat.transition_call_session(@call,1,''accepted'',clock_timestamp())',$runtime,$runtimeTx)
                    [void]$denied.Parameters.AddWithValue('call',$testCall)
                    if ($denied.ExecuteScalar() -ne $false) { throw 'Restored runtime transitioned a call without an issuer grant.' }
                    $denied.Dispose()
                    $grantSql = @'
SELECT andril_chat.issue_operation_grant('transition_call',@subject,@account,'social',@profile,
    @conversation,@call,'accepted',NULL::text,NULL::uuid,@pid,@txid)
'@
                    $grant = [Npgsql.NpgsqlCommand]::new($grantSql,$issuer)
                    [void]$grant.Parameters.AddWithValue('subject',$testSubject)
                    [void]$grant.Parameters.AddWithValue('account',$testAccount)
                    [void]$grant.Parameters.AddWithValue('profile',$testCallee)
                    [void]$grant.Parameters.AddWithValue('conversation',$testConversation)
                    [void]$grant.Parameters.AddWithValue('call',$testCall)
                    [void]$grant.Parameters.AddWithValue('pid',$backendPid)
                    [void]$grant.Parameters.AddWithValue('txid',$transactionId)
                    $token = $grant.ExecuteScalar(); $grant.Dispose()
                    if ($token -isnot [guid]) { throw 'Restored issuer did not mint a scoped grant.' }
                    $bind = [Npgsql.NpgsqlCommand]::new(@'
SELECT set_config('andril.chat_grant',@token,true),
       set_config('andril.subject',@subject,true),set_config('andril.account',@account,true),
       set_config('andril.module','social',true),set_config('andril.profile',@profile,true)
'@,$runtime,$runtimeTx)
                    [void]$bind.Parameters.AddWithValue('token',$token.ToString())
                    [void]$bind.Parameters.AddWithValue('subject',$testSubject.ToString())
                    [void]$bind.Parameters.AddWithValue('account',$testAccount.ToString())
                    [void]$bind.Parameters.AddWithValue('profile',$testCallee.ToString())
                    [void]$bind.ExecuteNonQuery(); $bind.Dispose()
                    $allowed = [Npgsql.NpgsqlCommand]::new('SELECT andril_chat.transition_call_session(@call,1,''accepted'',clock_timestamp())',$runtime,$runtimeTx)
                    [void]$allowed.Parameters.AddWithValue('call',$testCall)
                    if ($allowed.ExecuteScalar() -ne $true) { throw 'Restored scoped call transition was denied.' }
                    $allowed.Dispose(); $runtimeTx.Commit()
                } finally { $runtimeTx.Dispose() }
                foreach ($restricted in @($runtime,$issuer)) {
                    $direct = [Npgsql.NpgsqlCommand]::new('SELECT count(*) FROM andril_chat.operation_grants',$restricted)
                    try { [void]$direct.ExecuteScalar(); throw 'Restricted role read grant table after restore.' }
                    catch [Npgsql.PostgresException] { if ($_.Exception.SqlState -ne '42501') { throw } }
                    finally { $direct.Dispose() }
                }
                Write-Output 'Restored restricted runtime denied no-grant transition; scoped issuer grant allowed transition; direct grant-table reads denied.'
            } finally { $runtime.Dispose(); $issuer.Dispose(); $restoredSettings.Clear() }
            Write-Output 'Disposable local backup integrity and 20-track restore reconciliation verified.'
        } finally { $env:PATH = $savedPath }
    }
} finally {
    $secret = $null
    if (Test-Path -LiteralPath $passfile) { Remove-Item -LiteralPath $passfile -Force }
    if ($admin.State -eq [Data.ConnectionState]::Open) {
        if ($restoreDb) {
            $dropRestore = [Npgsql.NpgsqlCommand]::new("DROP DATABASE IF EXISTS `"$restoreDb`" WITH (FORCE)",$admin)
            [void]$dropRestore.ExecuteNonQuery(); $dropRestore.Dispose()
        }
        if ($createdDb) {
            $dropDb = [Npgsql.NpgsqlCommand]::new("DROP DATABASE IF EXISTS `"$dbName`" WITH (FORCE)",$admin)
            [void]$dropDb.ExecuteNonQuery(); $dropDb.Dispose()
        }
        if ($createdMessagingRoles) {
            $dropMessaging = [Npgsql.NpgsqlCommand]::new("DROP ROLE IF EXISTS andril_chat_grant_issuer; DROP ROLE IF EXISTS andril_chat_runtime; DROP ROLE IF EXISTS `"$accountsRole`"",$admin)
            [void]$dropMessaging.ExecuteNonQuery(); $dropMessaging.Dispose()
        }
        if ($createdDeploymentRoles) {
            $dropCanonicalRoles = [Npgsql.NpgsqlCommand]::new(@'
REVOKE andril_application_owner FROM andril_rehearsal;
REVOKE andril_accounts_migrator FROM andril_application_owner;
REVOKE andril_accounts_migrator, andril_application_owner FROM andril_deployment_migrator;
DROP ROLE IF EXISTS andril_deployment_migrator;
DROP ROLE IF EXISTS andril_application_owner;
'@,$admin)
            [void]$dropCanonicalRoles.ExecuteNonQuery(); $dropCanonicalRoles.Dispose()
        }
        if ($createdAccountsMigrator) {
            $dropAccountsOwner = [Npgsql.NpgsqlCommand]::new('DROP ROLE IF EXISTS andril_accounts_migrator',$admin)
            [void]$dropAccountsOwner.ExecuteNonQuery(); $dropAccountsOwner.Dispose()
        }
        if ($createdRole) {
            $dropRole = [Npgsql.NpgsqlCommand]::new("DROP ROLE IF EXISTS `"$roleName`"",$admin)
            [void]$dropRole.ExecuteNonQuery(); $dropRole.Dispose()
        }
    }
    $admin.Dispose()
    if ($backupDir -and (Test-Path -LiteralPath $backupDir)) {
        $expectedRoot = [IO.Path]::GetFullPath((Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'AndrilRehearsal\ReleaseVerification-Backups'))
        $resolvedBackup = (Resolve-Path -LiteralPath $backupDir).Path
        if (-not $resolvedBackup.StartsWith($expectedRoot.TrimEnd('\') + '\',[StringComparison]::OrdinalIgnoreCase)) {
            throw 'Backup cleanup path escaped the expected private directory.'
        }
        Remove-Item -LiteralPath $resolvedBackup -Recurse -Force
        Write-Output 'Temporary backup archive and sidecars removed.'
    }
}

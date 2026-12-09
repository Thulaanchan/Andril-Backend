<#
.SYNOPSIS
Reproducible dependency-ordered database migration and external SQL deployment script (B05-T06).

.DESCRIPTION
Prints or verifies the canonical 20-track plan offline. This wrapper supports isolated loopback
rehearsal only. The dedicated runner's separately gated hosted path is documented in
README-hosted-migration-gate.md. No password arguments accepted.
#>
[CmdletBinding()]
param(
    [switch]$DryRun,
    [switch]$VerifyOffline,
    [switch]$RehearseLocal,
    [int]$Port,
    [string]$DatabaseName,
    [string]$DatabaseUser
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$entitlementsSqlPath = Join-Path $PSScriptRoot 'install-canonical-entitlements.sql'
if (-not (Test-Path -LiteralPath $entitlementsSqlPath -PathType Leaf)) {
    throw "Required SQL script missing: $entitlementsSqlPath"
}

$tracks = @(
    @{ Order = 1;  Name = 'Accounts';                  Context = 'AccountsDbContext';                  Schema = 'andril_identity';            History = '__EFMigrationsHistory';                     Project = 'src/Andril.Persistence/Andril.Persistence.csproj' },
    @{ Order = 2;  Name = 'Economy';                   Context = 'EconomyDbContext';                   Schema = 'andril_economy';             History = '__EFMigrationsHistory_Economy';             Project = 'src/Andril.Persistence/Andril.Persistence.csproj' },
    @{ Order = 3;  Name = 'FinancialAuthority';        Context = 'FinancialAuthorityDbContext';        Schema = 'andril_security_authority';  History = '__EFMigrationsHistory_Authority';           Project = 'src/Andril.Persistence/Andril.Persistence.csproj' },
    @{ Order = 4;  Name = 'Social';                    Context = 'SocialDbContext';                    Schema = 'andril_social';              History = '__EFMigrationsHistory_Social';              Project = 'src/Andril.Persistence/Andril.Persistence.csproj' },
    @{ Order = 5;  Name = 'SocialRuntime';             Context = 'SocialRuntimeDbContext';             Schema = 'andril_social';              History = '__EFMigrationsHistory_SocialRuntime';       Project = 'src/Andril.Persistence/Andril.Persistence.csproj' },
    @{ Order = 6;  Name = 'Groups';                    Context = 'GroupsDbContext';                    Schema = 'andril_groups';              History = '__EFMigrationsHistory_Groups';              Project = 'src/Andril.Persistence/Andril.Persistence.csproj' },
    @{ Order = 7;  Name = 'Learning';                  Context = 'LearningDbContext';                  Schema = 'andril_learning';            History = '__EFMigrationsHistory_Learning';            Project = 'src/Andril.Persistence/Andril.Persistence.csproj' },
    @{ Order = 8;  Name = 'LearningCatalogue';         Context = 'LearningCatalogueDbContext';         Schema = 'andril_learning';            History = '__EFMigrationsHistory_LearningCatalogue';   Project = 'src/Andril.Persistence/Andril.Persistence.csproj' },
    @{ Order = 9;  Name = 'LearningCircles';           Context = 'LearningCirclesDbContext';           Schema = 'andril_learning';            History = '__EFMigrationsHistory_LearningCircles';     Project = 'src/Andril.Persistence/Andril.Persistence.csproj' },
    @{ Order = 10; Name = 'LearningPeerActivities';    Context = 'LearningPeerActivitiesDbContext';    Schema = 'andril_learning';            History = '__EFMigrationsHistory_LearningPeers';       Project = 'src/Andril.Persistence/Andril.Persistence.csproj' },
    @{ Order = 11; Name = 'LearningPrivateActivities'; Context = 'LearningPrivateActivitiesDbContext'; Schema = 'andril_learning';            History = '__EFMigrationsHistory_LearningPrivateActivities'; Project = 'src/Andril.Persistence/Andril.Persistence.csproj' },
    @{ Order = 12; Name = 'LearningPublications';      Context = 'LearningPublicationsDbContext';      Schema = 'andril_learning';            History = '__EFMigrationsHistory_LearningPublications'; Project = 'src/Andril.Persistence/Andril.Persistence.csproj' },
    @{ Order = 13; Name = 'LearningXpRead';            Context = 'LearningXpReadDbContext';            Schema = 'andril_learning';            History = '__EFMigrationsHistory_LearningXpRead';      Project = 'src/Andril.Persistence/Andril.Persistence.csproj' },
    @{ Order = 14; Name = 'LearningAi';                Context = 'LearningAiDbContext';                Schema = 'andril_ai';                  History = '__EFMigrationsHistory_AI';                  Project = 'src/Andril.Persistence/Andril.Persistence.csproj' },
    @{ Order = 15; Name = 'Diary';                     Context = 'DiaryDbContext';                     Schema = 'andril_diary';               History = '__EFMigrationsHistory_Diary';               Project = 'src/Andril.Persistence/Andril.Persistence.csproj' },
    @{ Order = 16; Name = 'HobbiesGallery';            Context = 'HobbiesGalleryDbContext';            Schema = 'andril_hobbies';             History = '__EFMigrationsHistory_Gallery';             Project = 'src/Andril.Persistence/Andril.Persistence.csproj' },
    @{ Order = 17; Name = 'HobbiesMap';                Context = 'HobbiesMapDbContext';                Schema = 'andril_hobbies';             History = '__EFMigrationsHistory_Map';                 Project = 'src/Andril.Persistence/Andril.Persistence.csproj' },
    @{ Order = 18; Name = 'HobbiesCommunity';          Context = 'HobbiesCommunityDbContext';          Schema = 'andril_hobbies';             History = '__EFMigrationsHistory_HobbiesCommunity';    Project = 'src/Andril.Persistence/Andril.Persistence.csproj' },
    @{ Order = 19; Name = 'MessagingStore';            Context = 'MessagingStoreDbContext';            Schema = 'andril_chat';                History = '__EFMigrationsHistory_Messaging';           Project = 'src/Andril.Persistence/Andril.Persistence.csproj' },
    @{ Order = 20; Name = 'Notifications';             Context = 'NotificationsDbContext';             Schema = 'andril_notifications';       History = '__EFMigrationsHistory_Notifications';       Project = 'src/Andril.Persistence/Andril.Persistence.csproj' }
)

Write-Host "ANDRIL Database Deployment Plan: $($tracks.Count) migration tracks + install-canonical-entitlements.sql" -ForegroundColor Cyan
foreach ($t in $tracks) {
    if ($t.Name -eq 'Groups') {
        Write-Host '  [05a] Install canonical entitlements before Groups'
    }
    Write-Host ("  [{0:D2}] {1,-26} -> {2}.""{3}""" -f $t.Order, $t.Context, $t.Schema, $t.History)
}

$modeCount = [int]$DryRun.IsPresent + [int]$VerifyOffline.IsPresent + [int]$RehearseLocal.IsPresent
if ($modeCount -ne 1) {
    throw 'Specify exactly one mode: -DryRun, -VerifyOffline, or -RehearseLocal. Hosted execution uses the dedicated runner gate.'
}
if ($DryRun) {
    Write-Host 'DryRun enabled: no database connection opened.' -ForegroundColor Yellow
    return
}

# Do not forward legacy connection strings or password environment variables to child processes.
foreach ($name in @('ANDRIL_MIGRATOR_CONNECTION', 'PGPASSWORD', 'PGSSLPASSWORD')) {
    if (Test-Path -LiteralPath "Env:$name") {
        throw "Remove the legacy secret environment variable $name from this shell before invoking the runner. Its value is not used or printed."
    }
}

$runner = Join-Path $repoRoot 'tools/Andril.DatabaseMigrator/Andril.DatabaseMigrator.csproj'
if (-not (Test-Path -LiteralPath $runner -PathType Leaf)) {
    throw 'Dedicated database runner is missing.'
}

if ($VerifyOffline) {
    if ($Port -or $DatabaseName -or $DatabaseUser) {
        throw 'Offline verification does not accept database connection settings.'
    }
    & dotnet run --project $runner --no-launch-profile -- --verify-offline
}
else {
    if ($Port -lt 1 -or $Port -gt 65535 -or
        $DatabaseName -cnotmatch '\Aandril_rehearsal_[a-z0-9_]{1,45}\z' -or
        $DatabaseUser -cnotmatch '\A[a-z_][a-z0-9_]{0,62}\z') {
        throw 'Supply an isolated rehearsal database name (andril_rehearsal_...), port and local role. The preserved rehearsal and hosted database are excluded.'
    }
    & dotnet run --project $runner --no-launch-profile -- --rehearse-local $Port $DatabaseName $DatabaseUser $entitlementsSqlPath
}
if ($LASTEXITCODE -ne 0) {
    throw 'Database runner failed. See its sanitized status; do not continue deployment.'
}

<#
.SYNOPSIS
Reproducible dependency-ordered database migration and external SQL deployment script (B05-T06).

.DESCRIPTION
Prints or executes the canonical 20-track Andril PostgreSQL schema deployment plan, validates TLS/SslMode
requirements for non-loopback targets, applies EF Core migrations in dependency order, and applies
scripts/database/install-canonical-entitlements.sql without weakening RLS or leaking credentials.
#>
[CmdletBinding()]
param(
    [string]$ConnectionString = $env:ANDRIL_MIGRATOR_CONNECTION,
    [switch]$DryRun,
    [switch]$SkipCanonicalEntitlements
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
    @{ Order = 2;  Name = 'FinancialAuthority';        Context = 'FinancialAuthorityDbContext';        Schema = 'andril_security_authority';  History = '__EFMigrationsHistory_Authority';           Project = 'src/Andril.Persistence/Andril.Persistence.csproj' },
    @{ Order = 3;  Name = 'Economy';                   Context = 'EconomyDbContext';                   Schema = 'andril_economy';             History = '__EFMigrationsHistory_Economy';             Project = 'src/Andril.Persistence/Andril.Persistence.csproj' },
    @{ Order = 4;  Name = 'Groups';                    Context = 'GroupsDbContext';                    Schema = 'andril_groups';              History = '__EFMigrationsHistory_Groups';              Project = 'src/Andril.Persistence/Andril.Persistence.csproj' },
    @{ Order = 5;  Name = 'LearningCatalogue';         Context = 'LearningCatalogueDbContext';         Schema = 'andril_learning';            History = '__EFMigrationsHistory_LearningCatalogue';   Project = 'src/Andril.Persistence/Andril.Persistence.csproj' },
    @{ Order = 6;  Name = 'Learning';                  Context = 'LearningDbContext';                  Schema = 'andril_learning';            History = '__EFMigrationsHistory_Learning';            Project = 'src/Andril.Persistence/Andril.Persistence.csproj' },
    @{ Order = 7;  Name = 'LearningCircles';           Context = 'LearningCirclesDbContext';           Schema = 'andril_learning';            History = '__EFMigrationsHistory_LearningCircles';     Project = 'src/Andril.Persistence/Andril.Persistence.csproj' },
    @{ Order = 8;  Name = 'LearningPeerActivities';    Context = 'LearningPeerActivitiesDbContext';    Schema = 'andril_learning';            History = '__EFMigrationsHistory_LearningPeers';       Project = 'src/Andril.Persistence/Andril.Persistence.csproj' },
    @{ Order = 9;  Name = 'LearningPrivateActivities'; Context = 'LearningPrivateActivitiesDbContext'; Schema = 'andril_learning';            History = '__EFMigrationsHistory_LearningPrivateActivities'; Project = 'src/Andril.Persistence/Andril.Persistence.csproj' },
    @{ Order = 10; Name = 'LearningPublications';      Context = 'LearningPublicationsDbContext';      Schema = 'andril_learning';            History = '__EFMigrationsHistory_LearningPublications'; Project = 'src/Andril.Persistence/Andril.Persistence.csproj' },
    @{ Order = 11; Name = 'LearningXpRead';            Context = 'LearningXpReadDbContext';            Schema = 'andril_learning';            History = '__EFMigrationsHistory_LearningXpRead';      Project = 'src/Andril.Persistence/Andril.Persistence.csproj' },
    @{ Order = 12; Name = 'LearningAi';                Context = 'LearningAiDbContext';                Schema = 'andril_ai';                  History = '__EFMigrationsHistory_AI';                  Project = 'src/Andril.Persistence/Andril.Persistence.csproj' },
    @{ Order = 13; Name = 'Diary';                     Context = 'DiaryDbContext';                     Schema = 'andril_diary';               History = '__EFMigrationsHistory_Diary';               Project = 'src/Andril.Persistence/Andril.Persistence.csproj' },
    @{ Order = 14; Name = 'HobbiesCommunity';          Context = 'HobbiesCommunityDbContext';          Schema = 'andril_hobbies';             History = '__EFMigrationsHistory_HobbiesCommunity';    Project = 'src/Andril.Persistence/Andril.Persistence.csproj' },
    @{ Order = 15; Name = 'HobbiesGallery';            Context = 'HobbiesGalleryDbContext';            Schema = 'andril_hobbies';             History = '__EFMigrationsHistory_Gallery';             Project = 'src/Andril.Persistence/Andril.Persistence.csproj' },
    @{ Order = 16; Name = 'HobbiesMap';                Context = 'HobbiesMapDbContext';                Schema = 'andril_hobbies';             History = '__EFMigrationsHistory_Map';                 Project = 'src/Andril.Persistence/Andril.Persistence.csproj' },
    @{ Order = 17; Name = 'Social';                    Context = 'SocialDbContext';                    Schema = 'andril_social';              History = '__EFMigrationsHistory_Social';              Project = 'src/Andril.Persistence/Andril.Persistence.csproj' },
    @{ Order = 18; Name = 'SocialRuntime';             Context = 'SocialRuntimeDbContext';             Schema = 'andril_social';              History = '__EFMigrationsHistory_SocialRuntime';       Project = 'src/Andril.Persistence/Andril.Persistence.csproj' },
    @{ Order = 19; Name = 'MessagingStore';            Context = 'MessagingStoreDbContext';            Schema = 'andril_chat';                History = '__EFMigrationsHistory_Messaging';           Project = 'src/Andril.Persistence/Andril.Persistence.csproj' },
    @{ Order = 20; Name = 'Notifications';             Context = 'NotificationsDbContext';             Schema = 'andril_notifications';       History = '__EFMigrationsHistory_Notifications';       Project = 'src/Andril.Persistence/Andril.Persistence.csproj' }
)

Write-Host "ANDRIL Database Deployment Plan: $($tracks.Count) migration tracks + install-canonical-entitlements.sql" -ForegroundColor Cyan
foreach ($t in $tracks) {
    Write-Host ("  [{0:D2}] {1,-26} -> {2}.""{3}""" -f $t.Order, $t.Context, $t.Schema, $t.History)
}

if ($DryRun) {
    Write-Host "DryRun enabled: no database connection opened." -ForegroundColor Yellow
    exit 0
}

if ([string]::IsNullOrWhiteSpace($ConnectionString)) {
    throw 'ANDRIL_MIGRATOR_CONNECTION (or -ConnectionString) is required when -DryRun is not specified.'
}

$isLoopback = $ConnectionString -match '(?i)(Host|Server)\s*=\s*(127\.0\.0\.1|localhost|::1)\b'
if (-not $isLoopback -and $ConnectionString -notmatch '(?i)SSL\s*Mode\s*=\s*VerifyFull\b') {
    throw 'Non-loopback PostgreSQL deployments require SSL Mode=VerifyFull.'
}

foreach ($t in $tracks) {
    Write-Host "Applying track $($t.Order)/$($tracks.Count): $($t.Context)..." -ForegroundColor Green
    dotnet ef database update --project (Join-Path $repoRoot $t.Project) --context $t.Context --connection $ConnectionString --no-build
    if ($LASTEXITCODE -ne 0) {
        throw "Migration track failed for $($t.Context)."
    }
}

if (-not $SkipCanonicalEntitlements) {
    $psql = Get-Command psql -ErrorAction SilentlyContinue
    if ($null -eq $psql) {
        throw 'psql CLI not found to apply install-canonical-entitlements.sql; invoke DatabaseDeploymentPlan.DeployAllAsync in .NET runtime or install PostgreSQL client tools.'
    }
    Write-Host "Applying scripts/database/install-canonical-entitlements.sql..." -ForegroundColor Green
    & $psql.Source $ConnectionString -v ON_ERROR_STOP=1 -f $entitlementsSqlPath
    if ($LASTEXITCODE -ne 0) {
        throw 'install-canonical-entitlements.sql failed.'
    }
}

Write-Host 'Database deployment completed cleanly.' -ForegroundColor Green

param([Parameter(Mandatory=$true)][string]$ConfigurationPath)

# Offline deployment preflight only. Never connects, migrates, grants roles, or enables flags.
$ErrorActionPreference='Stop'
if(-not(Test-Path -LiteralPath $ConfigurationPath -PathType Leaf)){throw 'CONFIGURATION_FILE_MISSING'}
$configuration=Get-Content -LiteralPath $ConfigurationPath -Raw|ConvertFrom-Json
$features=@('PrivateCv','PrivatePortfolios','PrivateDiary','OwnerActivities','PeerActivities','Publications','XpRead','ProjectImports','SetupRead','Catalogue','Home','Setup')
$active=@()
foreach($feature in $features){
    $section=$configuration.Learning.$feature
    if($null -eq $section){continue}
    if($null -ne $section.Enabled -and $section.Enabled -isnot [bool]){throw "BOOLEAN_REQUIRED:$feature"}
    if($section.Enabled){
        if([string]::IsNullOrWhiteSpace($section.RuntimeRole)){throw "RESTRICTED_ROLE_REQUIRED:$feature"}
        $active+=$feature
    }
}
if($active -contains 'ProjectImports' -and ($active -notcontains 'PrivateCv' -or $active -notcontains 'PrivatePortfolios')){throw 'IMPORT_REQUIRES_PRIVATE_CV_AND_PORTFOLIO'}
if($active -contains 'Setup' -and ($active -notcontains 'Catalogue' -or $active -notcontains 'SetupRead')){throw 'SETUP_REQUIRES_CATALOGUE_AND_PERSISTED_READS'}
if($configuration.Learning.Classrooms.Enabled -and
    (-not $configuration.SharedGroups.EnablePersistence -or -not $configuration.SharedGroups.EnableLearning)){throw 'CLASSROOM_REQUIRES_SHARED_GROUP_AUTHORITY'}
# No accepted runtime composition exists for these switches. Never treat arbitrary flags as approval.
foreach($held in @('CatalogueAdministration','Circles','Ai','AiHistory','Cleanup','Retention','XpAwards')){
    if($configuration.Learning.$held.Enabled){throw "UNSUPPORTED_AUTHORITY_REMAINS_HELD:$held"}
}
$repository=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$migrationDirectories=@('Accounts','Learning','LearningCatalogue','Diary','LearningPrivateActivities','LearningPeers','LearningPublications','LearningXpRead','Groups')
foreach($directory in $migrationDirectories){
    $path=Join-Path $repository ('src/Andril.Persistence/Migrations/'+$directory)
    if(-not(Test-Path -LiteralPath $path -PathType Container)){throw "MIGRATION_SOURCE_MISSING:$directory"}
}
# No connection strings, token values, names of roles, or private configuration are printed.
[pscustomobject]@{Configuration='ValidOffline';EnabledLearningFeatures=$active;MigrationSources='Present';DatabaseReadiness='NotVerified';Activation='NotPerformed';
    RequiredDeploymentChecks='M2 schema before Learning; private activities/publications before Peer V2; review SQL; apply migrations with owner role; reapply narrow runtime grants; verify FORCE RLS, non-owner restricted roles, backups and release rollback'}|ConvertTo-Json -Depth 3

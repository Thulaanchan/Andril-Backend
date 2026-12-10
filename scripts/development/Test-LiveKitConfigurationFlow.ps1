[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'LiveKitUserSecretsStorage.ps1')

$repositoryRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
$projectFile = Join-Path $repositoryRoot 'src\Andril.API\Andril.API.csproj'
$userSecretsId = Get-BackendUserSecretsId -ProjectFile $projectFile
if ($userSecretsId -cne 'andril-backend-api-dev') { throw 'Unexpected Backend API UserSecretsId.' }

$endpoints = Get-LiveKitEndpointsFromRtcUrl -RtcUrl 'wss://isolated-demo.livekit.cloud/'
if ($endpoints.ApiEndpoint -cne 'https://isolated-demo.livekit.cloud' -or
    $endpoints.RtcEndpoint -cne 'wss://isolated-demo.livekit.cloud') {
    throw 'WSS-to-HTTPS endpoint derivation failed.'
}

$tempRoot = [IO.Path]::GetFullPath($env:TEMP)
$separator = [IO.Path]::DirectorySeparatorChar
$tempPrefix = $tempRoot.TrimEnd($separator) + $separator
$testRoot = [IO.Path]::GetFullPath([IO.Path]::Combine(
    $tempRoot,
    'Andril-LiveKit-Configuration-Test-' + [Guid]::NewGuid().ToString('N')))
if (-not $testRoot.StartsWith($tempPrefix, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Isolated configuration path escaped the system temp directory.'
}

$runtimeEnvNames = @(
    'ANDRIL_Communication__LiveKit__Enabled',
    'ANDRIL_Communication__LiveKit__ApiEndpoint',
    'ANDRIL_Communication__LiveKit__RtcEndpoint',
    'ANDRIL_Communication__LiveKit__ApiKey',
    'ANDRIL_Communication__LiveKit__ApiSecret')
$previousEnvironment = @{}
foreach ($name in $runtimeEnvNames) { $previousEnvironment[$name] = [Environment]::GetEnvironmentVariable($name, 'Process') }

try {
    $seed = [ordered]@{ 'Unrelated:Keep' = 'existing-dummy-value' }
    $null = Save-LiveKitUserSecrets -AppDataRoot $testRoot -UserSecretsId ("  $userSecretsId  ") -Entries $seed
    foreach ($invalidId in @('../escape', '..\escape', 'bad/name', 'bad\name', 'bad id', '-bad', 'bad:id')) {
        $rejected = $false
        try { $null = Save-LiveKitUserSecrets -AppDataRoot $testRoot -UserSecretsId $invalidId -Entries $seed }
        catch { $rejected = $_.Exception.Message -like '*unsupported path characters*' }
        if (-not $rejected) { throw 'A traversal or invalid UserSecretsId was not rejected.' }
    }
    $entries = [ordered]@{
        'Communication:LiveKit:Enabled' = 'true'
        'Communication:LiveKit:ApiEndpoint' = $endpoints.ApiEndpoint
        'Communication:LiveKit:RtcEndpoint' = $endpoints.RtcEndpoint
        'Communication:LiveKit:ApiKey' = 'dummy-api-key-only'
        'Communication:LiveKit:ApiSecret' = 'dummy-api-secret-value-never-used-for-network-0001'
        'Communication:LiveKit:ServerTokenLifetimeSeconds' = '60'
        'Communication:LiveKit:RequestTimeoutSeconds' = '20'
        'Communication:Calling:Enabled' = 'true'
    }
    $saveResult = Save-LiveKitUserSecrets -AppDataRoot $testRoot -UserSecretsId $userSecretsId -Entries $entries
    $secretFile = [IO.Path]::Combine($testRoot, 'Microsoft', 'UserSecrets', $userSecretsId, 'secrets.json')
    $stored = ConvertFrom-LiveKitSecretsJson -Json ([IO.File]::ReadAllText($secretFile))
    foreach ($key in $entries.Keys) {
        if ([string]$stored[$key] -cne [string]$entries[$key]) { throw 'Isolated configuration readback mismatch.' }
    }
    if ($stored['Unrelated:Keep'] -cne 'existing-dummy-value' -or -not $saveResult.FilePresent) {
        throw 'Existing user-secrets entries were not preserved.'
    }

    $env:ANDRIL_Communication__LiveKit__Enabled = [string]$stored['Communication:LiveKit:Enabled']
    $env:ANDRIL_Communication__LiveKit__ApiEndpoint = [string]$stored['Communication:LiveKit:ApiEndpoint']
    $env:ANDRIL_Communication__LiveKit__RtcEndpoint = [string]$stored['Communication:LiveKit:RtcEndpoint']
    $env:ANDRIL_Communication__LiveKit__ApiKey = [string]$stored['Communication:LiveKit:ApiKey']
    $env:ANDRIL_Communication__LiveKit__ApiSecret = [string]$stored['Communication:LiveKit:ApiSecret']
    if ($env:ANDRIL_Communication__LiveKit__Enabled -cne 'true' -or
        $env:ANDRIL_Communication__LiveKit__ApiEndpoint -cne $endpoints.ApiEndpoint -or
        $env:ANDRIL_Communication__LiveKit__RtcEndpoint -cne $endpoints.RtcEndpoint) {
        throw 'Runtime environment configuration readback failed.'
    }

    $directory = Split-Path -Parent $secretFile
    if (Get-ChildItem -LiteralPath $directory -File | Where-Object { $_.Extension -in '.tmp', '.bak' }) {
        throw 'Temporary or backup files remained after configuration replacement.'
    }
    Write-Host 'Complete isolated LiveKit configuration flow passed for the actual Backend UserSecretsId. No network call or real credential was used.'
}
finally {
    foreach ($name in $runtimeEnvNames) { [Environment]::SetEnvironmentVariable($name, $previousEnvironment[$name], 'Process') }
    if (Test-Path -LiteralPath $testRoot) {
        $resolved = [IO.Path]::GetFullPath((Resolve-Path -LiteralPath $testRoot).Path)
        if (-not $resolved.StartsWith($tempPrefix, [StringComparison]::OrdinalIgnoreCase)) {
            throw 'Refusing cleanup because the isolated configuration directory is outside system temp.'
        }
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}

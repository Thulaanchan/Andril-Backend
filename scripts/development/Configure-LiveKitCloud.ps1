[CmdletBinding()]
param([switch]$SelfTest)

$ErrorActionPreference = 'Stop'
if ($PSVersionTable.PSVersion.Major -lt 5) {
    throw 'Windows PowerShell 5.1 or PowerShell 7 or newer is required.'
}
. (Join-Path $PSScriptRoot 'LiveKitUserSecretsStorage.ps1')

if ($SelfTest) {
    & (Join-Path $PSScriptRoot 'Test-LiveKitConfigurationFlow.ps1')
    return
}

function ConvertFrom-SecureInput([Security.SecureString]$Value) {
    $pointer = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($Value)
    try { [Runtime.InteropServices.Marshal]::PtrToStringBSTR($pointer) }
    finally { [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($pointer) }
}

$apiKeySecure = $null
$apiSecretSecure = $null
$apiKey = $null
$apiSecret = $null
$envNames = @(
    'ANDRIL_LiveKitSandbox__Enabled',
    'ANDRIL_LiveKitSandbox__ApiEndpoint',
    'ANDRIL_LiveKitSandbox__RtcEndpoint',
    'ANDRIL_LiveKitSandbox__ApiKey',
    'ANDRIL_LiveKitSandbox__ApiSecret',
    'ANDRIL_Communication__LiveKit__Enabled',
    'ANDRIL_Communication__LiveKit__ApiEndpoint',
    'ANDRIL_Communication__LiveKit__RtcEndpoint',
    'ANDRIL_Communication__LiveKit__ApiKey',
    'ANDRIL_Communication__LiveKit__ApiSecret',
    'ANDRIL_Communication__LiveKit__ServerTokenLifetimeSeconds',
    'ANDRIL_Communication__LiveKit__RequestTimeoutSeconds',
    'ANDRIL_RUN_LIVEKIT_SANDBOX'
)
$priorEnvironment = @{}
foreach ($name in $envNames) { $priorEnvironment[$name] = [Environment]::GetEnvironmentVariable($name, 'Process') }

try {
    $rtcText = Read-Host 'Paste the existing LiveKit Cloud WSS project URL (URL only; not a credential)'
    $apiKeySecure = Read-Host 'LiveKit API Key (masked input)' -AsSecureString
    $apiSecretSecure = Read-Host 'LiveKit API Secret (masked input)' -AsSecureString
    $apiKey = ConvertFrom-SecureInput $apiKeySecure
    $apiSecret = ConvertFrom-SecureInput $apiSecretSecure
    $apiKeySecure.Dispose()
    $apiSecretSecure.Dispose()
    $apiKeySecure = $null
    $apiSecretSecure = $null

    $endpoints = Get-LiveKitEndpointsFromRtcUrl -RtcUrl $rtcText
    if ([string]::IsNullOrWhiteSpace($apiKey) -or
        [Text.Encoding]::UTF8.GetByteCount($apiSecret) -lt 32) {
        throw 'The API key is required and the API secret must contain at least 32 UTF-8 bytes.'
    }

    $env:ANDRIL_LiveKitSandbox__Enabled = 'true'
    $env:ANDRIL_LiveKitSandbox__ApiEndpoint = $endpoints.ApiEndpoint
    $env:ANDRIL_LiveKitSandbox__RtcEndpoint = $endpoints.RtcEndpoint
    $env:ANDRIL_LiveKitSandbox__ApiKey = $apiKey
    $env:ANDRIL_LiveKitSandbox__ApiSecret = $apiSecret
    $env:ANDRIL_Communication__LiveKit__Enabled = 'true'
    $env:ANDRIL_Communication__LiveKit__ApiEndpoint = $endpoints.ApiEndpoint
    $env:ANDRIL_Communication__LiveKit__RtcEndpoint = $endpoints.RtcEndpoint
    $env:ANDRIL_Communication__LiveKit__ApiKey = $apiKey
    $env:ANDRIL_Communication__LiveKit__ApiSecret = $apiSecret
    $env:ANDRIL_Communication__LiveKit__ServerTokenLifetimeSeconds = '60'
    $env:ANDRIL_Communication__LiveKit__RequestTimeoutSeconds = '20'
    $env:ANDRIL_RUN_LIVEKIT_SANDBOX = 'true'

    $testScript = Join-Path $PSScriptRoot 'Test-LiveKitSandbox.ps1'
    & $testScript -Connect
    if ($LASTEXITCODE -ne 0) { throw 'LiveKit sandbox verification failed. Credentials remain only in current-user user-secrets; inspect provider readiness without printing credentials.' }

    $projectPath = Join-Path $PSScriptRoot '..\..\src\Andril.API\Andril.API.csproj'
    $userSecretsId = Get-BackendUserSecretsId -ProjectFile $projectPath
    $storageResult = Save-LiveKitUserSecrets -AppDataRoot $env:APPDATA -UserSecretsId $userSecretsId -Entries ([ordered]@{
        'Communication:LiveKit:Enabled' = 'true'
        'Communication:LiveKit:ApiEndpoint' = $endpoints.ApiEndpoint
        'Communication:LiveKit:RtcEndpoint' = $endpoints.RtcEndpoint
        'Communication:LiveKit:ApiKey' = $apiKey
        'Communication:LiveKit:ApiSecret' = $apiSecret
        'Communication:LiveKit:ServerTokenLifetimeSeconds' = '60'
        'Communication:LiveKit:RequestTimeoutSeconds' = '20'
        'Communication:Calling:Enabled' = 'true'
    })
    Write-Host 'LiveKit sandbox verification passed; settings are stored in the current Windows user-scoped .NET user-secrets file. Values are not displayed.'
    Write-Host 'Production Backend client room creation, participant token issuance, and room deletion ran in the opt-in test.'
}
finally {
    foreach ($name in $envNames) { [Environment]::SetEnvironmentVariable($name, $priorEnvironment[$name], 'Process') }
    if ($apiKeySecure) { $apiKeySecure.Dispose() }
    if ($apiSecretSecure) { $apiSecretSecure.Dispose() }
    $apiKey = $null
    $apiSecret = $null
    $rtcText = $null
    $storageResult = $null
}

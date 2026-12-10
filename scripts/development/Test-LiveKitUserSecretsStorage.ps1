[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'LiveKitUserSecretsStorage.ps1')

$tempRoot = [IO.Path]::GetFullPath($env:TEMP)
$separator = [IO.Path]::DirectorySeparatorChar
$tempPrefix = $tempRoot.TrimEnd($separator) + $separator
$testRoot = [IO.Path]::GetFullPath([IO.Path]::Combine(
    $tempRoot,
    'Andril-LiveKit-SecretsStorage-Test-' + [Guid]::NewGuid().ToString('N')))
if (-not $testRoot.StartsWith($tempPrefix, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Isolated storage-test path escaped the system temp directory.'
}

try {
    $first = [ordered]@{
        'Unrelated:Keep' = 'non-secret-existing-value'
        'Communication:LiveKit:ApiKey' = 'dummy-key-only'
    }
    $firstResult = Save-LiveKitUserSecrets -AppDataRoot $testRoot -UserSecretsId 'isolated-test' -Entries $first
    $secretsDirectory = [IO.Path]::Combine($testRoot, 'Microsoft', 'UserSecrets', 'isolated-test')
    $secretsFile = [IO.Path]::Combine($secretsDirectory, 'secrets.json')
    if (-not $firstResult.Changed -or -not [IO.File]::Exists($secretsFile)) {
        throw 'Initial isolated user-secrets write failed.'
    }
    $aclBeforeReplace = (Get-Acl -LiteralPath $secretsFile).Sddl

    $second = [ordered]@{
        'Communication:LiveKit:ApiKey' = 'dummy-key-updated'
        'Communication:LiveKit:ApiSecret' = 'dummy-secret-only'
    }
    $secondResult = Save-LiveKitUserSecrets -AppDataRoot $testRoot -UserSecretsId 'isolated-test' -Entries $second
    $stored = ConvertFrom-LiveKitSecretsJson -Json ([IO.File]::ReadAllText($secretsFile))
    if (-not $secondResult.Changed -or
        $stored['Unrelated:Keep'] -cne 'non-secret-existing-value' -or
        $stored['Communication:LiveKit:ApiKey'] -cne 'dummy-key-updated' -or
        $stored['Communication:LiveKit:ApiSecret'] -cne 'dummy-secret-only') {
        throw 'Atomic replacement failed to preserve or update isolated entries.'
    }
    if ((Get-Acl -LiteralPath $secretsFile).Sddl -cne $aclBeforeReplace) {
        throw 'Atomic replacement changed the existing secrets-file security descriptor.'
    }
    if (Get-ChildItem -LiteralPath $secretsDirectory -Filter '*.tmp' -File) {
        throw 'A temporary secrets file remained after atomic replacement.'
    }
    # Read and write as the current identity, which confirms its inherited directory
    # permissions work. The storage helper does not modify or broaden any ACL.
    $check = [IO.File]::Open($secretsFile, [IO.FileMode]::Open, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
    $check.Dispose()
    $acl = Get-Acl -LiteralPath $secretsFile
    if (-not $acl.AreAccessRulesProtected) {
        # The temp file inherits the directory's existing security descriptor.
        $parentAcl = Get-Acl -LiteralPath $secretsDirectory
        $parentRules = @{}
        foreach ($rule in $parentAcl.Access) {
            $signature = $rule.IdentityReference.Value + '|' + $rule.AccessControlType + '|' + $rule.FileSystemRights
            $parentRules[$signature] = $true
        }
        foreach ($rule in $acl.Access) {
            $signature = $rule.IdentityReference.Value + '|' + $rule.AccessControlType + '|' + $rule.FileSystemRights
            if (-not $parentRules.ContainsKey($signature)) {
                throw 'The replacement file ACL is broader than the isolated directory ACL.'
            }
        }
    }
    Write-Host 'Isolated user-secrets storage test passed: path creation, current-user write, ACL, preservation, atomic replacement, and temp cleanup.'
}
finally {
    if (Test-Path -LiteralPath $testRoot) {
        $resolved = [IO.Path]::GetFullPath((Resolve-Path -LiteralPath $testRoot).Path)
        if (-not $resolved.StartsWith($tempPrefix, [StringComparison]::OrdinalIgnoreCase)) {
            throw 'Refusing cleanup because the isolated test directory is outside system temp.'
        }
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}

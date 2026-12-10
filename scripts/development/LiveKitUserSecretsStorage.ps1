function Get-BackendUserSecretsId {
    param([Parameter(Mandatory)][string]$ProjectFile)

    [xml]$project = Get-Content -Raw -LiteralPath $ProjectFile
    $node = $project.SelectSingleNode('/Project/PropertyGroup/UserSecretsId')
    if ($null -eq $node) { throw 'The Backend API project has no UserSecretsId.' }
    $value = ([string]$node.InnerText).Trim()
    if ($value -cnotmatch '\A[A-Za-z0-9][A-Za-z0-9._\x2D]{0,127}\z') {
        throw 'The Backend UserSecretsId contains unsupported path characters.'
    }
    return $value
}

function Get-LiveKitEndpointsFromRtcUrl {
    param([Parameter(Mandatory)][string]$RtcUrl)

    $rtcUri = $null
    if (-not [Uri]::TryCreate($RtcUrl.Trim(), [UriKind]::Absolute, [ref]$rtcUri) -or
        $rtcUri.Scheme -cne 'wss' -or [string]::IsNullOrWhiteSpace($rtcUri.Host) -or
        -not [string]::IsNullOrEmpty($rtcUri.UserInfo) -or
        -not [string]::IsNullOrEmpty($rtcUri.Query) -or
        -not [string]::IsNullOrEmpty($rtcUri.Fragment) -or $rtcUri.AbsolutePath -cne '/') {
        throw 'The supplied project URL must be a WSS origin with no path, query, fragment, or embedded credentials.'
    }

    $apiBuilder = [UriBuilder]::new($rtcUri)
    $apiBuilder.Scheme = 'https'
    $apiBuilder.Port = -1
    $apiBuilder.Path = '/'
    $apiBuilder.Query = ''
    $apiBuilder.Fragment = ''
    return [PSCustomObject]@{
        ApiEndpoint = $apiBuilder.Uri.AbsoluteUri.TrimEnd('/')
        RtcEndpoint = $rtcUri.AbsoluteUri.TrimEnd('/')
    }
}

function ConvertFrom-LiveKitSecretsJson {
    param([Parameter(Mandatory)][string]$Json)

    $parsed = ConvertFrom-Json -InputObject $Json -ErrorAction Stop
    $settings = [ordered]@{}
    if ($parsed -is [System.Collections.IDictionary]) {
        foreach ($key in $parsed.Keys) { $settings[[string]$key] = $parsed[$key] }
    }
    elseif ($null -ne $parsed -and $parsed -is [PSCustomObject]) {
        foreach ($property in $parsed.PSObject.Properties) { $settings[$property.Name] = $property.Value }
    }
    else {
        throw 'Existing user-secrets JSON must contain an object.'
    }
    return ,$settings
}

function Test-LiveKitSecretsDirectoryWritable {
    param([Parameter(Mandatory)][string]$Directory)

    $probe = [IO.Path]::Combine($Directory, '.write-check-' + [Guid]::NewGuid().ToString('N') + '.tmp')
    try {
        $stream = [IO.File]::Open(
            $probe,
            [IO.FileMode]::CreateNew,
            [IO.FileAccess]::Write,
            [IO.FileShare]::None)
        $stream.Dispose()
    }
    catch [UnauthorizedAccessException] {
        throw 'The current Windows user cannot write to the user-secrets directory.'
    }
    finally {
        if ([IO.File]::Exists($probe)) { [IO.File]::Delete($probe) }
    }
}

function Save-LiveKitUserSecrets {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$AppDataRoot,
        [Parameter(Mandatory)][string]$UserSecretsId,
        [Parameter(Mandatory)][System.Collections.IDictionary]$Entries
    )

    $UserSecretsId = $UserSecretsId.Trim()
    if ($UserSecretsId -cnotmatch '\A[A-Za-z0-9][A-Za-z0-9._\x2D]{0,127}\z') {
        throw 'The Backend UserSecretsId contains unsupported path characters.'
    }
    $appData = [IO.Path]::GetFullPath($AppDataRoot)
    $secretsRoot = [IO.Path]::Combine($appData, 'Microsoft', 'UserSecrets')
    $directory = [IO.Path]::GetFullPath([IO.Path]::Combine($secretsRoot, $UserSecretsId))
    $file = [IO.Path]::Combine($directory, 'secrets.json')

    $null = [IO.Directory]::CreateDirectory($directory)
    if (-not [IO.Directory]::Exists($directory)) {
        throw 'Could not create the Backend user-secrets directory.'
    }
    Test-LiveKitSecretsDirectoryWritable -Directory $directory

    $settings = [ordered]@{}
    if ([IO.File]::Exists($file)) {
        try {
            $existingJson = [IO.File]::ReadAllText($file)
            if (-not [string]::IsNullOrWhiteSpace($existingJson)) {
                $existingSettings = ConvertFrom-LiveKitSecretsJson -Json $existingJson
                foreach ($key in $existingSettings.Keys) { $settings[$key] = $existingSettings[$key] }
            }
        }
        catch {
            throw 'Existing user-secrets JSON is invalid; it was left unchanged.'
        }
    }

    $changed = $false
    foreach ($key in $Entries.Keys) {
        $value = [string]$Entries[$key]
        if (-not $settings.Contains($key) -or [string]$settings[$key] -cne $value) {
            $settings[$key] = $value
            $changed = $true
        }
    }
    if (-not $changed -and [IO.File]::Exists($file)) {
        return [PSCustomObject]@{ Changed = $false; FilePresent = $true }
    }

    $json = $null
    $tempFile = $null
    $backupFile = $null
    try {
        $json = ConvertTo-Json -InputObject $settings -Depth 100
        $tempFile = [IO.Path]::Combine(
            $directory,
            'secrets.json.' + [Guid]::NewGuid().ToString('N') + '.tmp')

        # Create the adjacent temp file first so it inherits the existing user-secrets
        # directory ACL; permissions are verified, never broadened or rewritten.
        $stream = [IO.File]::Open(
            $tempFile,
            [IO.FileMode]::CreateNew,
            [IO.FileAccess]::Write,
            [IO.FileShare]::None)
        $stream.Dispose()

        # Recreate/check the resolved parent immediately before WriteAllText to avoid the
        # previous missing-directory failure, and ensure source/target share one directory.
        $resolvedDirectory = [IO.Directory]::CreateDirectory($directory).FullName
        if (-not [IO.Directory]::Exists($resolvedDirectory) -or
            [IO.Path]::GetDirectoryName($tempFile) -ne $resolvedDirectory) {
            throw 'Resolved user-secrets destination directory is unavailable.'
        }
        Test-LiveKitSecretsDirectoryWritable -Directory $resolvedDirectory
        [IO.File]::WriteAllText($tempFile, $json, [Text.UTF8Encoding]::new($false))

        if ([IO.File]::Exists($file)) {
            # File.Replace is supported by Windows PowerShell/.NET Framework and PowerShell 7.
            # The uniquely named backup is adjacent and removed after the atomic replacement.
            $backupFile = [IO.Path]::Combine(
                $directory,
                'secrets.json.' + [Guid]::NewGuid().ToString('N') + '.bak')
            [IO.File]::Replace($tempFile, $file, $backupFile)
            [IO.File]::Delete($backupFile)
            $backupFile = $null
        }
        else {
            [IO.File]::Move($tempFile, $file)
        }
        $tempFile = $null
    }
    finally {
        if ($tempFile -and [IO.File]::Exists($tempFile)) { [IO.File]::Delete($tempFile) }
        if ($backupFile -and [IO.File]::Exists($backupFile)) { [IO.File]::Delete($backupFile) }
        $json = $null
        $settings = $null
        $existingJson = $null
        $existingSettings = $null
    }

    [PSCustomObject]@{ Changed = $true; FilePresent = [IO.File]::Exists($file) }
}

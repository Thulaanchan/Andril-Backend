function Get-QaSha256([string]$Value) {
    $sha256 = [Security.Cryptography.SHA256]::Create()
    try {
        [BitConverter]::ToString($sha256.ComputeHash([Text.Encoding]::UTF8.GetBytes($Value))).Replace('-', '').ToLowerInvariant()
    } finally {
        $sha256.Dispose()
    }
}

function Read-QaJsonFile([string]$Path) {
    $json = Get-Content -LiteralPath $Path -Raw
    if ($json.TrimStart() -notmatch '^\[') { throw 'Invalid JSON array.' }
    $parsed = ConvertFrom-Json -InputObject $json
    $records = New-Object System.Collections.ArrayList
    foreach ($item in @($parsed)) {
        if ($null -eq $item) { continue }
        if ($item -isnot [System.Management.Automation.PSCustomObject]) { throw 'Invalid JSON record.' }
        $record = @{}
        foreach ($property in $item.PSObject.Properties) { $record[$property.Name] = $property.Value }
        $null = $records.Add($record)
    }
    return ,$records.ToArray()
}

function Test-QaPositiveInteger($Value) {
    ($Value -is [int] -or $Value -is [long]) -and $Value -gt 0 -and $Value -le [int]::MaxValue
}

function Read-QaHistoryDispositions([string]$Path, [switch]$RequireComplete) {
    # Exact complete-record authorization: thirteen unchanged FIX03/SEC01 records,
    # five non-STEP54 Catalogue occurrences (including this PUB-06 record) and two STEP54 dispositions.
    # New fingerprints require independent M2 reviewer acceptance before merge.
    # Canonical field order is $fields below, LF-separated UTF-8.
    # All metadata, including evidence, introducing commit and decision, is pinned.
    $approvedRecordHashes = @{
        '0d704324938e56a88527f137595b7b78d0057e0a:docs/M5_Frontend_API_Readiness_20261125.md:generic-api-key:47' = '59c2f3ff5abe79fb4378686d3502955eb24b0b3638d84380143e106eb7951780'
        '2d9c419bfc816832c2ae30df2c7c62063ebbde11:docs/M5_Frontend_API_Readiness_20261125.md:generic-api-key:42' = '291c6a2b908b0ce18b129be8c33e51989c21f111882943ed93272619f4bcf8c0'
        '915c27ad4c62a0b61f77f6ddbee09a7d4d56e5e9:docs/M5_Frontend_API_Readiness_20261125.md:generic-api-key:42' = '56ffbfef64d0c94da0936ffd525f67493660afd1d8f056640eea9df206a4345c'
        'ffbce2a62ccc711c5d7aa133a19dc892e2654479:docs/M5_Frontend_API_Readiness_20261125.md:generic-api-key:42' = '3440c611980c7667e0b36fdea400016aa4a96a15706e0caaca8116a0c8f06935'
        '028f4222e89c2a98332e7641f9d296eefc5809c7:tests/Andril.SecurityTests/AI/AiEndpointSecurityTests.cs:generic-api-key:617' = '5d08b7bb46e5ec1c09f99b258eaa08b49742399f567db6262d1343a0c1402e5e'
        '469da2150612877a3dbf577413e4b9f368f818dc:tests/Andril.SecurityTests/AI/AiEndpointSecurityTests.cs:generic-api-key:617' = '352bfe49e7af8e917c09d0fb960ecf44a4fb61c9d5aa9da519e7f9026e81fbfe'
        '4fb1f389ce8858c44224d87d01ed5a69de21e8b0:tests/Andril.SecurityTests/AI/AiEndpointSecurityTests.cs:generic-api-key:617' = '85591c886994e01db8ea078b3d0010dc8adf7de3c62ca61d1a3b3fbdcf011b95'
        '58218ac21c5435373e3fa3971324ca30ce0782da:tests/Andril.SecurityTests/AI/AiEndpointSecurityTests.cs:generic-api-key:617' = '2733dd147f494de62440a912fc1471721bc38e26ecdee6f8ba9f7367f1c95c15'
        'b19a793750047f0ed3cbfac3522417fdd3a302b5:tests/Andril.SecurityTests/AI/AiEndpointSecurityTests.cs:generic-api-key:617' = '9cb5032372b234b91af0385e81d5fc1069c9c8a8cd0bcebaf00a4c0cdf64dd87'
        '3acfb7b230d244eb46bb83360a3b509adcb703a8:tests/Andril.SecurityTests/Groups/GroupMembershipControllerTests.cs:generic-api-key:487' = 'd9f1c7d02a154b19987ea32fc0a32296263db384e195b83a4421c7a7b051ea45'
        'a21f9256500b73fd1eea74ccf8af0792830cde52:tests/Andril.SecurityTests/Groups/GroupMembershipControllerTests.cs:generic-api-key:487' = '0e08c1d6afacb5d658a1079ec4a90b3416e8fd0554d580b42146524c72fbbc26'
        '326f9ababf98ee007f227e941ff2bd0396480235:tests/Andril.SecurityTests/Authentication/M2ApiInventoryAcceptanceTests.cs:generic-api-key:83' = '98a62d288199c9b2cb1fede9e0966fad528dda1e0de56eda6402d3c4501a8fb4'
        '326f9ababf98ee007f227e941ff2bd0396480235:tests/Andril.SecurityTests/Authentication/M2ApiInventoryAcceptanceTests.cs:generic-api-key:124' = '21201c272d9bccd2be789b8e162dbed4c09284e20e8644ffc85388459c996713'
        '7acf83120a1b2bfcfc2f0e7e786c0680f6584d35:contracts/flutter/learning_catalogue_v1.g.dart:generic-api-key:2' = '53da087af2f4bbfb10840689c4427de974ad5a21491b7a7eab7805297ab30bce'
        'f8f30f25cbb2501760d51e3b2a4941b9a4b45b2b:contracts/flutter/learning_catalogue_v1.g.dart:generic-api-key:2' = 'ae62624ebdb49136bc2baa79d942539bffc358a66b1f665751729fde9a6edce1'
        '3238d4d28fc51eaebc9ba56443fe1d2e2abfb661:contracts/flutter/learning_catalogue_v1.g.dart:generic-api-key:2' = 'c6385cb8f41b6c6494c90964c387ad2f863e73c38e55f481c9e6e07d099d202d'
        '078e26a4fcd3185d9e0cbbd70cbb023b85ef76d2:contracts/flutter/learning_catalogue_v1.g.dart:generic-api-key:2' = '149fb6a892c9eaebafeef5810cf40b788788405baa231c889a6dee88928eff7a'
        '0fca296724e42f3cfb2be04835746ac296a9acfe:contracts/flutter/learning_catalogue_v1.g.dart:generic-api-key:2' = '8d9528a0406660aae337a4bc3e6498aeffc87e2eeee13a7bdb288881a1b94941'
        '9e66a1876e100c5d0c96544ec247401aea29f75e:contracts/flutter/learning_catalogue_v1.g.dart:generic-api-key:2' = 'fff60372a5dc978263152dd6c18b72b3926b384f40f89ac87a6f1e741b46f19c'
        '07bd7c48bd2753b16460696a1505eea0a0bd1a4f:tests/Andril.SecurityTests/Groups/GroupMembershipControllerTests.cs:generic-api-key:487' = '126bc15653ac7978cd3ff5a1d3d487250ba6e7a7fce473757ccc633f27b1e432'
    }
    $records = Read-QaJsonFile $Path
    if ($records -isnot [array] -or $records.Count -eq 0) { throw 'Invalid historical disposition manifest.' }
    $entries = [Collections.Generic.Dictionary[string, object]]::new([StringComparer]::Ordinal)
    $fields = @('commit', 'introducingCommit', 'rule', 'path', 'line', 'endLine',
        'startColumn', 'endColumn', 'fingerprint', 'classification', 'evidence', 'decision')
    foreach ($record in $records) {
        if ($record -isnot [Collections.IDictionary] -or $record.Count -ne $fields.Count -or
            @($record.Keys | Where-Object { $_ -cnotin $fields }).Count -ne 0 -or
            $record.commit -isnot [string] -or $record.commit -cnotmatch '^[0-9a-f]{40}$' -or
            $record.introducingCommit -isnot [string] -or $record.introducingCommit -cnotmatch '^[0-9a-f]{40}$' -or
            $record.rule -isnot [string] -or $record.rule -cnotmatch '^[a-z0-9-]+$' -or
            $record.path -isnot [string] -or $record.path -cnotmatch '^(?:[A-Za-z0-9_.-]+/)+[A-Za-z0-9_.-]+$' -or
            $record.path -match '(?:^|/)\.\.?(?:/|$)' -or
            !(Test-QaPositiveInteger $record.line) -or !(Test-QaPositiveInteger $record.endLine) -or
            !(Test-QaPositiveInteger $record.startColumn) -or !(Test-QaPositiveInteger $record.endColumn) -or
            $record.endLine -lt $record.line -or
            ($record.endLine -eq $record.line -and $record.endColumn -lt $record.startColumn) -or
            $record.fingerprint -isnot [string] -or
            $record.fingerprint -cne ('{0}:{1}:{2}:{3}' -f $record.commit, $record.path, $record.rule, $record.line) -or
            $record.classification -isnot [string] -or $record.classification -cnotin 'synthetic-fixture', 'false-positive' -or
            $record.evidence -isnot [string] -or [string]::IsNullOrWhiteSpace($record.evidence) -or
            $record.decision -isnot [string] -or
            !$approvedRecordHashes.ContainsKey($record.fingerprint) -or
            (Get-QaSha256 (($fields | ForEach-Object { [string]$record[$_] }) -join "`n")) -cne $approvedRecordHashes[$record.fingerprint] -or
            $entries.ContainsKey($record.fingerprint)) {
            throw 'Invalid or duplicate historical disposition.'
        }
        $entries.Add($record.fingerprint, $record)
    }
    if ($RequireComplete -and $entries.Count -ne $approvedRecordHashes.Count) {
        throw 'Incomplete approved historical disposition inventory.'
    }
    return ,$entries
}

function Get-QaHistoryScope([string]$Repository, [string]$Revision, $Dispositions) {
    if ($null -eq $Dispositions -or ($Revision -cne 'HEAD' -and $Revision -cnotmatch '^[0-9a-f]{40}$')) {
        throw 'Invalid scanner history scope.'
    }
    $shallow = & git -C $Repository rev-parse --is-shallow-repository 2>$null
    if ($LASTEXITCODE -ne 0 -or $shallow -cne 'false') { throw 'Cannot verify complete scanner history.' }
    $boundary = & git -C $Repository rev-parse --verify ($Revision + '^{commit}') 2>$null
    if ($LASTEXITCODE -ne 0 -or $boundary -cnotmatch '^[0-9a-f]{40}$') { throw 'Cannot verify scanner revision.' }
    $traversal = @('--full-history', '--diff-merges=first-parent')
    $commits = @(& git -C $Repository log @traversal --format=%H --no-patch $boundary 2>$null)
    if ($LASTEXITCODE -ne 0 -or $commits.Count -eq 0) { throw 'Cannot enumerate scanner history.' }

    $reachable = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($commit in $commits) {
        if ($commit -cnotmatch '^[0-9a-f]{40}$' -or !$reachable.Add($commit)) {
            throw 'Invalid scanner traversal output.'
        }
    }
    if (!$reachable.Contains($boundary)) { throw 'Scanner traversal omitted its verified revision.' }

    $expected = [Collections.Generic.Dictionary[string, object]]::new([StringComparer]::Ordinal)
    $outside = [Collections.Generic.List[string]]::new()
    foreach ($key in $Dispositions.Keys) {
        $entry = $Dispositions[$key]
        if ($reachable.Contains($entry.commit)) { $expected.Add($key, $entry) }
        else { $outside.Add($key) }
    }
    [pscustomobject]@{
        revision = $boundary
        logOptions = ($traversal + $boundary) -join ' '
        commitCount = $reachable.Count
        expected = $expected
        outside = $outside.ToArray()
    }
}

function Get-QaGitleaksResult([string]$Mode, [int]$ExitCode, [string]$Report, $Dispositions) {
    $findings = [Collections.Generic.List[object]]::new()
    $accepted = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $reportValid = $false
    try {
        $records = Read-QaJsonFile $Report
        if ($records -isnot [array]) { throw 'Invalid scanner report.' }
        foreach ($record in $records) {
            if ($record -isnot [Collections.IDictionary] -or
                $record.RuleID -isnot [string] -or $record.RuleID -cnotmatch '^[a-z0-9-]+$' -or
                $record.File -isnot [string] -or [string]::IsNullOrWhiteSpace($record.File) -or
                !(Test-QaPositiveInteger $record.StartLine) -or !(Test-QaPositiveInteger $record.EndLine) -or
                !(Test-QaPositiveInteger $record.StartColumn) -or !(Test-QaPositiveInteger $record.EndColumn) -or
                $record.EndLine -lt $record.StartLine -or
                ($record.EndLine -eq $record.StartLine -and $record.EndColumn -lt $record.StartColumn) -or
                ($Mode -eq 'git' -and ($record.Commit -isnot [string] -or $record.Commit -cnotmatch '^[0-9a-f]{40}$' -or
                    $record.Fingerprint -isnot [string] -or
                    $record.Fingerprint -cne ('{0}:{1}:{2}:{3}' -f $record.Commit, $record.File, $record.RuleID, $record.StartLine)))) {
                throw 'Invalid scanner finding.'
            }

            $disposition = 'current-source'
            if ($Mode -eq 'git') {
                $disposition = 'unresolved'
                if ($null -ne $Dispositions -and $Dispositions.ContainsKey($record.Fingerprint)) {
                    $entry = $Dispositions[$record.Fingerprint]
                    if ($entry.line -eq $record.StartLine -and $entry.endLine -eq $record.EndLine -and
                        $entry.startColumn -eq $record.StartColumn -and $entry.endColumn -eq $record.EndColumn -and
                        $accepted.Add($record.Fingerprint)) {
                        $disposition = $entry.classification
                    }
                }
            }
            $findings.Add([ordered]@{
                rule = $record.RuleID
                commit = if ($Mode -eq 'git') { $record.Commit } else { $null }
                line = $record.StartLine
                endLine = $record.EndLine
                startColumn = $record.StartColumn
                endColumn = $record.EndColumn
                pathSha256 = Get-QaSha256 $record.File
                fingerprintSha256 = if ($Mode -eq 'git') { Get-QaSha256 $record.Fingerprint } else { $null }
                disposition = $disposition
            })
        }
        $reportValid = $true
    } catch {
        # Scanner fields and parser errors can contain source values. Do not forward either.
    }
    $unresolved = if ($Mode -eq 'git') { $findings.Count - $accepted.Count } else { 0 }
    $missing = if ($Mode -eq 'git' -and $null -ne $Dispositions) { $Dispositions.Count - $accepted.Count } else { 0 }
    $status = if (!$reportValid -or ($ExitCode -eq 0 -and $findings.Count -ne 0) -or
        ($ExitCode -eq 42 -and $findings.Count -eq 0) -or $ExitCode -notin 0, 42) { 'scanner or report failure' }
        elseif ($Mode -eq 'git' -and $null -eq $Dispositions) { 'invalid historical dispositions' }
        elseif ($unresolved -gt 0 -or $missing -gt 0 -or ($Mode -eq 'dir' -and $findings.Count -gt 0)) { 'findings' }
        else { 'passed' }
    [ordered]@{
        mode = $Mode
        status = $status
        exitCode = $ExitCode
        count = $findings.Count
        acceptedHistory = $accepted.Count
        unresolvedHistory = $unresolved
        missingDispositions = $missing
        currentSource = if ($Mode -eq 'dir') { $findings.Count } else { 0 }
        findings = $findings.ToArray()
    }
}

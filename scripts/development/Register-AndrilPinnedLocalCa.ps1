<#
.SYNOPSIS
Pins a specific public-only local development CA/server certificate PEM for PowerShell HTTPS calls
when the local ASP.NET Core development certificate is not installed in the Windows Root store.
Never disables TLS validation or accepts arbitrary untrusted certificates.
#>
function Enable-AndrilPinnedLocalCa {
    [CmdletBinding()]
    param([string]$LocalCaPemPath = '')

    if ([string]::IsNullOrWhiteSpace($LocalCaPemPath)) {
        return
    }
    if (-not (Test-Path -LiteralPath $LocalCaPemPath -PathType Leaf)) {
        throw "Local public CA PEM file not found: $LocalCaPemPath"
    }
    $pemText = Get-Content -LiteralPath $LocalCaPemPath -Raw
    if ($pemText -match 'PRIVATE KEY') {
        throw 'Refusing to load private key material into TLS trust pinning.'
    }
    if ($pemText -notmatch '-----BEGIN CERTIFICATE-----\s*([\s\S]+?)\s*-----END CERTIFICATE-----') {
        throw "Invalid PEM certificate format in $LocalCaPemPath"
    }
    $derBytes = [Convert]::FromBase64String(($Matches[1] -replace '\s+', ''))
    $pinnedCert = [System.Security.Cryptography.X509Certificates.X509Certificate2]::new($derBytes)
    $pinnedThumbprint = $pinnedCert.Thumbprint
    if ([string]::IsNullOrWhiteSpace($pinnedThumbprint)) {
        throw "Failed to read thumbprint from $LocalCaPemPath"
    }

    if (-not ('AndrilPinnedLocalCa' -as [type])) {
        Add-Type -TypeDefinition @'
using System;
using System.Net;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;

public static class AndrilPinnedLocalCa
{
    public static void Register(string expectedThumbprint)
    {
        ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
        ServicePointManager.ServerCertificateValidationCallback = (sender, cert, chain, errors) =>
        {
            if (errors == SslPolicyErrors.None) return true;
            if (errors != SslPolicyErrors.RemoteCertificateChainErrors || cert == null) return false;
            var x509 = cert as X509Certificate2 ?? new X509Certificate2(cert);
            return string.Equals(x509.Thumbprint, expectedThumbprint, StringComparison.Ordinal);
        };
    }
}
'@
    }
    [AndrilPinnedLocalCa]::Register($pinnedThumbprint)
}

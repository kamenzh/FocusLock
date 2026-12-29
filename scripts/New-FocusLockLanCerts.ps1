#Requires -Version 5.1
<#
.SYNOPSIS
    Generates a private FocusLock PKI (Root CA, LAN Server TLS cert, and Admin Client mTLS cert).
.DESCRIPTION
    Uses the built-in Windows PKI New-SelfSignedCertificate cmdlet (fully compatible with
    Windows PowerShell 5.1 / .NET Framework 4.8) to mint:
      1. focuslock-ca.cer     (Private FocusLock Root CA public certificate)
      2. focuslock-server.pfx (HTTPS Server certificate signed by FocusLock Root CA with DNS + IP SANs)
      3. focuslock-client.pfx (Admin Client mTLS certificate signed by FocusLock Root CA)

    Temporary entries placed in Cert:\CurrentUser\My during generation are removed automatically
    in a finally block so private keys are not left behind in the interactive user store.
#>
[CmdletBinding()]
param(
    [string]$OutputDirectory = (Join-Path $env:ProgramData 'FocusLock\Certs'),
    [string[]]$DnsNames = @($env:COMPUTERNAME, 'localhost'),
    [string[]]$IpAddresses = @(),
    [ValidateRange(30, 3650)][int]$ValidityDays = 825,
    [ValidateRange(1, 65535)][int]$HttpsPort = 42832,
    [string]$ClientName = 'FocusLock-Admin-Client',
    [SecureString]$ServerPfxPassword,
    [SecureString]$ClientPfxPassword,
    [switch]$Force
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function New-RandomPassword {
    param([int]$Length = 24)
    $alphabet = 'ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789!@#$%^-_'
    $bytes = New-Object byte[] $Length
    $rng = [System.Security.Cryptography.RandomNumberGenerator]::Create()
    try {
        $rng.GetBytes($bytes)
    } finally {
        $rng.Dispose()
    }
    $chars = for ($i = 0; $i -lt $Length; $i++) {
        $alphabet[$bytes[$i] % $alphabet.Length]
    }
    [Array]::Clear($bytes, 0, $bytes.Length)
    return (-join $chars)
}

function ConvertTo-SecureStringPlain {
    param([string]$PlainText)
    $sec = New-Object System.Security.SecureString
    foreach ($ch in $PlainText.ToCharArray()) {
        $sec.AppendChar($ch)
    }
    $sec.MakeReadOnly()
    return $sec
}

function Get-Sha256Thumbprint {
    param([System.Security.Cryptography.X509Certificates.X509Certificate2]$Certificate)
    $sha256 = [System.Security.Cryptography.SHA256]::Create()
    try {
        $hash = $sha256.ComputeHash($Certificate.RawData)
        return ([BitConverter]::ToString($hash).Replace('-', ''))
    } finally {
        $sha256.Dispose()
    }
}

function Get-LocalLanIPv4Addresses {
    $detected = @()
    try {
        $detected = @(Get-NetIPAddress -AddressFamily IPv4 -ErrorAction Stop |
            Where-Object {
                $_.IPAddress -notlike '127.*' -and
                $_.IPAddress -notlike '169.254.*' -and
                $_.PrefixOrigin -ne 'WellKnown'
            } |
            Select-Object -ExpandProperty IPAddress -Unique)
    } catch {
        $detected = @()
    }
    return $detected
}

if (-not (Get-Command -Name 'New-SelfSignedCertificate' -ErrorAction SilentlyContinue)) {
    throw 'The Windows PKI cmdlet New-SelfSignedCertificate is required and was not found on this host.'
}

$resolvedOut = [System.IO.Path]::GetFullPath([Environment]::ExpandEnvironmentVariables($OutputDirectory))
New-Item -ItemType Directory -Path $resolvedOut -Force | Out-Null

$caCerPath = Join-Path $resolvedOut 'focuslock-ca.cer'
$serverPfxPath = Join-Path $resolvedOut 'focuslock-server.pfx'
$clientPfxPath = Join-Path $resolvedOut 'focuslock-client.pfx'

foreach ($artifact in @($caCerPath, $serverPfxPath, $clientPfxPath)) {
    if ((Test-Path -LiteralPath $artifact) -and -not $Force) {
        throw "Certificate file already exists: '$artifact'. Re-run with -Force to overwrite."
    }
}

$cleanDns = @($DnsNames | Where-Object { -not [string]::IsNullOrWhiteSpace($_) } | ForEach-Object { $_.Trim() } | Select-Object -Unique)
if ($cleanDns.Count -eq 0) {
    $cleanDns = @($env:COMPUTERNAME, 'localhost')
}

$cleanIps = @($IpAddresses | Where-Object { -not [string]::IsNullOrWhiteSpace($_) } | ForEach-Object { $_.Trim() })
if ($cleanIps.Count -eq 0) {
    $cleanIps = @(Get-LocalLanIPv4Addresses)
}
if ($cleanIps -notcontains '127.0.0.1') {
    $cleanIps += '127.0.0.1'
}
$validatedIps = @()
foreach ($ipText in ($cleanIps | Select-Object -Unique)) {
    $parsedIp = $null
    if (-not [System.Net.IPAddress]::TryParse($ipText, [ref]$parsedIp)) {
        throw "Invalid IP address supplied in -IpAddresses: '$ipText'."
    }
    $validatedIps += $parsedIp.IPAddressToString
}

$generatedServerPassword = $null
if ($null -eq $ServerPfxPassword) {
    $generatedServerPassword = New-RandomPassword
    $ServerPfxPassword = ConvertTo-SecureStringPlain -PlainText $generatedServerPassword
}

$generatedClientPassword = $null
if ($null -eq $ClientPfxPassword) {
    $generatedClientPassword = New-RandomPassword
    $ClientPfxPassword = ConvertTo-SecureStringPlain -PlainText $generatedClientPassword
}

$sanParts = @()
foreach ($dns in $cleanDns) { $sanParts += "dns=$dns" }
foreach ($ip in $validatedIps) { $sanParts += "ipaddress=$ip" }
$sanExtension = '2.5.29.17={text}' + ($sanParts -join '&')

$storePath = 'Cert:\CurrentUser\My'
$createdThumbprints = New-Object System.Collections.Generic.List[string]
$now = Get-Date
$caNotAfter = $now.AddDays([Math]::Max($ValidityDays, 3650))
$leafNotAfter = $now.AddDays($ValidityDays)

try {
    Write-Host 'Creating FocusLock Private LAN Root CA...'
    $caCert = New-SelfSignedCertificate `
        -Subject 'CN=FocusLock Private LAN Root CA' `
        -FriendlyName 'FocusLock Private LAN Root CA' `
        -CertStoreLocation $storePath `
        -Provider 'Microsoft Software Key Storage Provider' `
        -KeyAlgorithm RSA `
        -KeyLength 2048 `
        -HashAlgorithm SHA256 `
        -KeyExportPolicy Exportable `
        -KeyUsage CertSign, CRLSign `
        -TextExtension @('2.5.29.19={critical}{text}ca=true&pathlength=0') `
        -NotBefore $now.AddMinutes(-5) `
        -NotAfter $caNotAfter
    $createdThumbprints.Add($caCert.Thumbprint)

    Export-Certificate -Cert $caCert -FilePath $caCerPath -Type CERT -Force | Out-Null

    Write-Host "Creating FocusLock LAN Server TLS certificate (SANs: $($sanParts -join ', '))..."
    $serverCert = New-SelfSignedCertificate `
        -Subject "CN=$($cleanDns[0])" `
        -FriendlyName 'FocusLock LAN HTTPS Server' `
        -Signer $caCert `
        -CertStoreLocation $storePath `
        -Provider 'Microsoft Software Key Storage Provider' `
        -KeyAlgorithm RSA `
        -KeyLength 2048 `
        -HashAlgorithm SHA256 `
        -KeyExportPolicy Exportable `
        -KeyUsage DigitalSignature, KeyEncipherment `
        -TextExtension @(
            $sanExtension,
            '2.5.29.37={text}1.3.6.1.5.5.7.3.1',
            '2.5.29.19={critical}{text}ca=false'
        ) `
        -NotBefore $now.AddMinutes(-5) `
        -NotAfter $leafNotAfter
    $createdThumbprints.Add($serverCert.Thumbprint)

    Export-PfxCertificate -Cert $serverCert -FilePath $serverPfxPath -Password $ServerPfxPassword -Force | Out-Null

    Write-Host "Creating FocusLock Admin Client mTLS certificate (CN=$ClientName)..."
    $clientCert = New-SelfSignedCertificate `
        -Subject "CN=$ClientName" `
        -FriendlyName "FocusLock LAN Client ($ClientName)" `
        -Signer $caCert `
        -CertStoreLocation $storePath `
        -Provider 'Microsoft Software Key Storage Provider' `
        -KeyAlgorithm RSA `
        -KeyLength 2048 `
        -HashAlgorithm SHA256 `
        -KeyExportPolicy Exportable `
        -KeyUsage DigitalSignature, KeyEncipherment `
        -TextExtension @(
            '2.5.29.37={text}1.3.6.1.5.5.7.3.2',
            '2.5.29.19={critical}{text}ca=false'
        ) `
        -NotBefore $now.AddMinutes(-5) `
        -NotAfter $leafNotAfter
    $createdThumbprints.Add($clientCert.Thumbprint)

    Export-PfxCertificate -Cert $clientCert -FilePath $clientPfxPath -Password $ClientPfxPassword -Force | Out-Null

    $caSha1 = $caCert.Thumbprint
    $caSha256 = Get-Sha256Thumbprint -Certificate $caCert
    $serverSha1 = $serverCert.Thumbprint
    $serverSha256 = Get-Sha256Thumbprint -Certificate $serverCert
    $clientSha1 = $clientCert.Thumbprint
    $clientSha256 = Get-Sha256Thumbprint -Certificate $clientCert

    Write-Host ''
    Write-Host '=== FocusLock LAN mTLS Certificates Generated ==='
    Write-Host "Output Directory : $resolvedOut"
    Write-Host ''
    Write-Host "Root CA (.cer)   : $caCerPath"
    Write-Host "  SHA-1          : $caSha1"
    Write-Host "  SHA-256        : $caSha256"
    Write-Host ''
    Write-Host "Server (.pfx)    : $serverPfxPath"
    Write-Host "  SHA-1          : $serverSha1"
    Write-Host "  SHA-256        : $serverSha256"
    if ($null -ne $generatedServerPassword) {
        Write-Host "  PFX Password   : $generatedServerPassword"
        Write-Host '  (Store via machine env var Lan__ServerCertificatePassword rather than committing to git.)'
    }
    Write-Host ''
    Write-Host "Client (.pfx)    : $clientPfxPath"
    Write-Host "  SHA-1          : $clientSha1"
    Write-Host "  SHA-256        : $clientSha256"
    if ($null -ne $generatedClientPassword) {
        Write-Host "  PFX Password   : $generatedClientPassword"
    }

    $snippet = [ordered]@{
        Lan = [ordered]@{
            Enabled                  = $true
            ListenAddress            = '0.0.0.0'
            HttpsPort                = $HttpsPort
            ServerCertificatePath    = $serverPfxPath
            TrustedClientCaPath      = $caCerPath
            AllowedClientThumbprints = @($clientSha256)
            RequireClientCertificate = $true
            WebAppEnabled            = $true
        }
    } | ConvertTo-Json -Depth 4

    Write-Host ''
    Write-Host '=== appsettings.Local.json Snippet ==='
    Write-Host $snippet
    Write-Host ''
    Write-Host 'Next steps:'
    Write-Host '  1. Set environment variable Lan__ServerCertificatePassword to the Server PFX password.'
    Write-Host '  2. Restrict NTFS permissions on focuslock-server.pfx to Administrators and the FocusLock service account.'
    Write-Host '  3. Install focuslock-ca.cer (Trusted Root) and focuslock-client.pfx on your admin phone/PC.'
    Write-Host "  4. Run scripts\Set-FocusLockFirewall.ps1 -Action Enable -Port $HttpsPort to allow Private-network access."
} finally {
    foreach ($thumb in $createdThumbprints) {
        $certItemPath = Join-Path $storePath $thumb
        if (Test-Path -LiteralPath $certItemPath) {
            Remove-Item -LiteralPath $certItemPath -DeleteKey -Force -ErrorAction SilentlyContinue
        }
    }
}

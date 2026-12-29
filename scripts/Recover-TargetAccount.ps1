#Requires -Version 5.1
#Requires -RunAsAdministrator
[CmdletBinding(SupportsShouldProcess = $true)]
param(
    [string]$ConfigurationPath = '',
    [ValidateSet('Development', 'Production')][string]$Environment = 'Development',
    [string]$StateDirectory = '',
    [string]$ServiceName = ''
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if (-not [Environment]::Is64BitProcess) {
    throw 'Run Recover-TargetAccount.ps1 from 64-bit Windows PowerShell.'
}

function Get-JsonSectionValue {
    param([object]$Object, [string]$Section, [string]$Property)
    if ($null -eq $Object) { return $null }
    $sectionProp = $Object.PSObject.Properties[$Section]
    if ($null -eq $sectionProp -or $null -eq $sectionProp.Value) { return $null }
    $valueProp = $sectionProp.Value.PSObject.Properties[$Property]
    if ($null -eq $valueProp) { return $null }
    return $valueProp.Value
}

function Resolve-InstalledServiceConfigDirectory {
    param([string[]]$CandidateServiceNames)

    foreach ($svcName in $CandidateServiceNames) {
        if ([string]::IsNullOrWhiteSpace($svcName)) { continue }
        try {
            $cimService = Get-CimInstance -ClassName Win32_Service -Filter "Name='$svcName'" -ErrorAction SilentlyContinue
            if ($null -ne $cimService -and -not [string]::IsNullOrWhiteSpace($cimService.PathName)) {
                $rawPath = $cimService.PathName.Trim()
                if ($rawPath.StartsWith('"')) {
                    $closingQuote = $rawPath.IndexOf('"', 1)
                    if ($closingQuote -gt 1) { $rawPath = $rawPath.Substring(1, $closingQuote - 1) }
                } else {
                    $firstSpace = $rawPath.IndexOf(' ')
                    if ($firstSpace -gt 0) { $rawPath = $rawPath.Substring(0, $firstSpace) }
                }
                $expandedPath = [Environment]::ExpandEnvironmentVariables($rawPath)
                if (Test-Path -LiteralPath $expandedPath -PathType Leaf) {
                    return (Split-Path -Path $expandedPath -Parent)
                }
            }
        } catch { }
    }
    return ''
}

function Resolve-FocusLockRecoveryConfiguration {
    param(
        [string]$ExplicitConfigurationPath = '',
        [string]$EnvironmentName = 'Development',
        [string]$ExplicitStateDirectory = '',
        [string]$InstalledServiceName = '',
        [string]$ScriptRootPath = ''
    )

    $configDir = ''
    $explicitCustomFile = ''

    if (-not [string]::IsNullOrWhiteSpace($ExplicitConfigurationPath)) {
        $resolvedExplicit = (Resolve-Path -LiteralPath $ExplicitConfigurationPath -ErrorAction Stop).Path
        if (Test-Path -LiteralPath $resolvedExplicit -PathType Container) {
            $configDir = $resolvedExplicit
        } else {
            $configDir = Split-Path -Path $resolvedExplicit -Parent
            $leaf = Split-Path -Path $resolvedExplicit -Leaf
            if ($leaf -ine 'appsettings.json' -and
                $leaf -ine "appsettings.$EnvironmentName.json" -and
                $leaf -ine 'appsettings.Local.json') {
                $explicitCustomFile = $resolvedExplicit
            }
        }
    } else {
        if ($EnvironmentName -eq 'Production' -or -not [string]::IsNullOrWhiteSpace($InstalledServiceName)) {
            $candidates = New-Object 'System.Collections.Generic.List[string]'
            if (-not [string]::IsNullOrWhiteSpace($InstalledServiceName)) { $candidates.Add($InstalledServiceName) }
            $candidates.Add('FocusLock')
            $candidates.Add('LockService')
            $configDir = Resolve-InstalledServiceConfigDirectory -CandidateServiceNames $candidates.ToArray()
        }

        if ([string]::IsNullOrWhiteSpace($configDir)) {
            $baseRoot = if (-not [string]::IsNullOrWhiteSpace($ScriptRootPath)) { $ScriptRootPath } else { $PSScriptRoot }
            $fallbackDir = Join-Path $baseRoot '..\LockService'
            if (Test-Path -LiteralPath $fallbackDir -PathType Container) {
                $configDir = (Resolve-Path -LiteralPath $fallbackDir -ErrorAction Stop).Path
            } else {
                throw "Configuration directory not found. Pass -ConfigurationPath explicitly."
            }
        }
    }

    # Exact C# Program.cs configuration precedence:
    # 1. appsettings.json
    # 2. appsettings.$Environment.json
    # 3. appsettings.Local.json
    # 4. Environment variables (AccountEnforcement__*, Service__StateDirectory)
    # 5. -StateDirectory explicit parameter
    $target = ''
    $recovery = ''
    $directory = '%ProgramData%\FocusLock'
    $loadedFiles = New-Object 'System.Collections.Generic.List[string]'

    $layerFiles = New-Object 'System.Collections.Generic.List[string]'
    $layerFiles.Add((Join-Path $configDir 'appsettings.json'))
    $layerFiles.Add((Join-Path $configDir "appsettings.$EnvironmentName.json"))
    $layerFiles.Add((Join-Path $configDir 'appsettings.Local.json'))
    if (-not [string]::IsNullOrWhiteSpace($explicitCustomFile)) {
        $layerFiles.Add($explicitCustomFile)
    }

    foreach ($layerPath in $layerFiles) {
        if (-not (Test-Path -LiteralPath $layerPath -PathType Leaf)) { continue }
        # Recovery reads data only. It never evaluates configuration as PowerShell code.
        $layer = Get-Content -LiteralPath $layerPath -Raw | ConvertFrom-Json
        $loadedFiles.Add($layerPath)

        $value = Get-JsonSectionValue $layer 'AccountEnforcement' 'TargetUsername'
        if ($null -ne $value) { $target = [string]$value }
        $value = Get-JsonSectionValue $layer 'AccountEnforcement' 'RecoveryAdminUsername'
        if ($null -ne $value) { $recovery = [string]$value }
        $value = Get-JsonSectionValue $layer 'Service' 'StateDirectory'
        if ($null -ne $value -and -not [string]::IsNullOrWhiteSpace([string]$value)) { $directory = [string]$value }
    }

    if ($loadedFiles.Count -eq 0 -and -not [string]::IsNullOrWhiteSpace($ExplicitConfigurationPath)) {
        throw "Configuration file not found: $ExplicitConfigurationPath"
    }

    # Match standard service environment overrides. Command-line state overrides must be supplied here too.
    if (Test-Path Env:AccountEnforcement__TargetUsername) { $target = $env:AccountEnforcement__TargetUsername }
    if (Test-Path Env:AccountEnforcement__RecoveryAdminUsername) { $recovery = $env:AccountEnforcement__RecoveryAdminUsername }
    if (Test-Path Env:Service__StateDirectory) {
        if (-not [string]::IsNullOrWhiteSpace($env:Service__StateDirectory)) {
            $directory = $env:Service__StateDirectory
        }
    }
    if (-not [string]::IsNullOrWhiteSpace($ExplicitStateDirectory)) { $directory = $ExplicitStateDirectory }

    $directory = [Environment]::ExpandEnvironmentVariables($directory)
    if ([string]::IsNullOrWhiteSpace($directory) -or
        -not [IO.Path]::IsPathRooted($directory) -or
        $directory -notmatch '^([A-Za-z]:[\\/]|\\\\[^\\/]+[\\/][^\\/]+)') {
        throw 'StateDirectory must be a fully-qualified absolute path.'
    }
    $directory = [IO.Path]::GetFullPath($directory)

    return [pscustomobject]@{
        TargetUsername        = $target
        RecoveryAdminUsername = $recovery
        StateDirectory        = $directory
        ConfigDirectory       = $configDir
        LoadedFiles           = $loadedFiles.ToArray()
    }
}

function Add-FocusLockChainedAuditEntry {
    param(
        [Parameter(Mandatory)][string]$AuditDirectory,
        [Parameter(Mandatory)][string]$FileName,
        [Parameter(Mandatory)][string]$PreviousFileName,
        [Parameter(Mandatory)][string]$TimestampUtc,
        [Parameter(Mandatory)][string]$EventName,
        [string]$ReasonCode = '',
        [long]$MaxFileBytes = 5242880
    )

    $genesisHash = '0000000000000000000000000000000000000000000000000000000000000000'
    [IO.Directory]::CreateDirectory($AuditDirectory) | Out-Null
    $path = Join-Path $AuditDirectory $FileName
    $previousPath = Join-Path $AuditDirectory $PreviousFileName

    [long]$lastSequence = 0
    [string]$previousHash = $genesisHash

    if (Test-Path -LiteralPath $path -PathType Leaf) {
        $fileInfo = New-Object IO.FileInfo $path
        if ($fileInfo.Length -ge $MaxFileBytes) {
            Move-Item -LiteralPath $path -Destination $previousPath -Force
        } else {
            $lines = [IO.File]::ReadAllLines($path, [Text.Encoding]::UTF8)
            for ($i = $lines.Length - 1; $i -ge 0; $i--) {
                $line = $lines[$i]
                if ([string]::IsNullOrWhiteSpace($line)) { continue }
                try {
                    $parsed = $line | ConvertFrom-Json
                    if ($null -eq $parsed) { continue }
                    $tsProp = $parsed.PSObject.Properties['timestampUtc']
                    $evProp = $parsed.PSObject.Properties['event']
                    $seqProp = $parsed.PSObject.Properties['sequence']
                    $hashProp = $parsed.PSObject.Properties['entryHash']
                    if ($null -eq $tsProp -or $null -eq $evProp -or $null -eq $seqProp -or $null -eq $hashProp) { continue }
                    if ([string]::IsNullOrEmpty([string]$evProp.Value)) { continue }
                    $parsedTs = [DateTimeOffset]::MinValue
                    $tsValid = ($tsProp.Value -is [DateTime] -or $tsProp.Value -is [DateTimeOffset]) -or
                        ([DateTimeOffset]::TryParse([string]$tsProp.Value, [Globalization.CultureInfo]::InvariantCulture, [Globalization.DateTimeStyles]::RoundtripKind, [ref]$parsedTs))
                    if (-not $tsValid) { continue }
                    [long]$seqVal = [long]$seqProp.Value
                    [string]$hashVal = [string]$hashProp.Value
                    if ($seqVal -ge 1 -and $hashVal -cmatch '^[0-9a-f]{64}$') {
                        $lastSequence = $seqVal
                        $previousHash = $hashVal
                        break
                    }
                } catch {
                    continue
                }
            }
        }
    }

    [long]$nextSequence = $lastSequence + 1
    $reasonForHash = if ($null -eq $ReasonCode) { '' } else { $ReasonCode }
    # Exact canonical format matching LockService.Security.FileSecurityAudit.ComputeEntryHash:
    # "{sequence}|{timestampUtc:O}|{eventName}|{reasonCode ?? ""}|{previousHash}"
    $payload = "$nextSequence|$TimestampUtc|$EventName|$reasonForHash|$previousHash"

    $sha256 = [Security.Cryptography.SHA256]::Create()
    try {
        $hashBytes = $sha256.ComputeHash([Text.Encoding]::UTF8.GetBytes($payload))
        $entryHash = ([BitConverter]::ToString($hashBytes)).Replace('-', '').ToLowerInvariant()
    } finally {
        $sha256.Dispose()
    }

    $auditEntry = [ordered]@{
        timestampUtc = $TimestampUtc
        event        = $EventName
        reasonCode   = $ReasonCode
        sequence     = $nextSequence
        previousHash = $previousHash
        entryHash    = $entryHash
    } | ConvertTo-Json -Compress

    $utf8NoBom = New-Object Text.UTF8Encoding $false
    [IO.File]::AppendAllText($path, $auditEntry + "`n", $utf8NoBom)
}

function Write-FocusLockRecoveryAudit {
    param(
        [Parameter(Mandatory)][string]$StateDirectory,
        [string]$ReasonCode = 'AdminRecoveryScript',
        [long]$MaxFileBytes = 5242880
    )

    $auditDirectory = Join-Path $StateDirectory 'audit'
    $timestampUtc = [DateTimeOffset]::UtcNow.ToString('O', [Globalization.CultureInfo]::InvariantCulture)

    Add-FocusLockChainedAuditEntry `
        -AuditDirectory $auditDirectory `
        -FileName 'security-audit.jsonl' `
        -PreviousFileName 'security-audit.previous.jsonl' `
        -TimestampUtc $timestampUtc `
        -EventName 'RecoveryCompleted' `
        -ReasonCode $ReasonCode `
        -MaxFileBytes $MaxFileBytes

    Add-FocusLockChainedAuditEntry `
        -AuditDirectory $auditDirectory `
        -FileName 'state-audit.jsonl' `
        -PreviousFileName 'state-audit.previous.jsonl' `
        -TimestampUtc $timestampUtc `
        -EventName 'RecoveryCompleted' `
        -ReasonCode $ReasonCode `
        -MaxFileBytes $MaxFileBytes
}

if (-not [string]::IsNullOrWhiteSpace($ServiceName) -and $ServiceName -notmatch '^[A-Za-z0-9_-]{1,64}$') {
    throw 'ServiceName must contain 1 to 64 alphanumeric, hyphen, or underscore characters.'
}

$resolvedConfig = Resolve-FocusLockRecoveryConfiguration `
    -ExplicitConfigurationPath $ConfigurationPath `
    -EnvironmentName $Environment `
    -ExplicitStateDirectory $StateDirectory `
    -InstalledServiceName $ServiceName `
    -ScriptRootPath $PSScriptRoot

$target = $resolvedConfig.TargetUsername
$recovery = $resolvedConfig.RecoveryAdminUsername
$directory = $resolvedConfig.StateDirectory

if ([string]::IsNullOrWhiteSpace($target) -or $target -ne $target.Trim() -or $target.Length -gt 20 -or
    $target.EndsWith('.') -or $target -match '[\\/"\[\]:|<>+=;,?*@\x00-\x1f]') {
    throw 'Configure a single unqualified local TargetUsername before recovery.'
}
if ($target -eq $recovery) { throw 'Refusing to operate on the configured recovery administrator.' }

# Include indirect local group membership and resolve localized privileged group names by SID.
if (-not ('FocusLockRecoveryGroups' -as [type])) {
Add-Type -TypeDefinition @"
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;
public static class FocusLockRecoveryGroups {
    [DllImport("Netapi32.dll", CharSet=CharSet.Unicode)]
    static extern uint NetUserGetLocalGroups(string server, string user, uint level, uint flags,
        out IntPtr buffer, uint length, out uint read, out uint total);
    [DllImport("Netapi32.dll")] static extern uint NetApiBufferFree(IntPtr buffer);
    public static bool IsAdministrator(string user) {
        var privileged = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var admin = ((NTAccount)new SecurityIdentifier("S-1-5-32-544").Translate(typeof(NTAccount))).Value;
        privileged.Add(admin.Substring(admin.IndexOf('\\') + 1));
        string[] optionalSids = new[] { "S-1-5-32-551", "S-1-5-32-548", "S-1-5-32-549" };
        foreach (string sid in optionalSids) {
            try {
                var name = ((NTAccount)new SecurityIdentifier(sid).Translate(typeof(NTAccount))).Value;
                privileged.Add(name.Substring(name.IndexOf('\\') + 1));
            } catch (IdentityNotMappedException) { }
        }
        IntPtr buffer;
        uint read, total;
        uint code = NetUserGetLocalGroups(null, user, 0, 1, out buffer, uint.MaxValue, out read, out total);
        try {
            if (code != 0) throw new Win32Exception((int)code);
            if (read != total) throw new InvalidOperationException("Incomplete group membership results.");
            for (int i = 0; i < read; i++) {
                string group = Marshal.PtrToStringUni(Marshal.ReadIntPtr(buffer, i * IntPtr.Size));
                if (group != null && privileged.Contains(group)) return true;
            }
            return false;
        } finally { if (buffer != IntPtr.Zero) NetApiBufferFree(buffer); }
    }
}
"@
}

function Get-ValidatedTarget {
    $account = Get-LocalUser -Name $target -ErrorAction Stop
    if ($account.PrincipalSource -ne 'Local') { throw 'Only a local SAM account can be recovered.' }
    $sid = $account.SID.Value
    if ($sid -notmatch '^S-1-5-21-\d+-\d+-\d+-(\d+)$' -or [uint32]$Matches[1] -lt 1000) {
        throw 'Built-in and system accounts cannot be recovered by this script.'
    }
    if ($sid -eq [Security.Principal.WindowsIdentity]::GetCurrent().User.Value) { throw 'Refusing to modify the current administrator identity.' }
    if ([FocusLockRecoveryGroups]::IsAdministrator($target)) { throw 'Refusing to operate on an administrator account.' }
    return $account
}

$initial = Get-ValidatedTarget
Write-Host "Configuration directory: $($resolvedConfig.ConfigDirectory) ($Environment)"
if ($resolvedConfig.LoadedFiles.Count -gt 0) {
    Write-Host "Loaded config layers:    $($resolvedConfig.LoadedFiles -join ', ')"
}
Write-Host "Configured local target: $target"
Write-Host "State directory:         $directory"
Write-Host 'Only this configured Standard account will be enabled. No sessions will be signed out.'
if (-not $PSCmdlet.ShouldProcess($target, 'Stop FocusLock service, enable configured target, and archive active state')) { return }

$servicesToStop = New-Object 'System.Collections.Generic.List[string]'
$seenServices = @{}
foreach ($candidateSvc in @($ServiceName, 'FocusLock', 'LockService')) {
    if ([string]::IsNullOrWhiteSpace($candidateSvc)) { continue }
    $key = $candidateSvc.ToLowerInvariant()
    if (-not $seenServices.ContainsKey($key)) {
        $seenServices[$key] = $true
        $servicesToStop.Add($candidateSvc)
    }
}

foreach ($svcName in $servicesToStop) {
    $service = Get-Service -Name $svcName -ErrorAction SilentlyContinue
    if ($service -and $service.Status -ne 'Stopped') {
        Write-Host "Stopping installed service $svcName"
        Stop-Service -Name $svcName -ErrorAction Stop
        $service.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(30))
    }
}

New-Item -ItemType Directory -Path $directory -Force | Out-Null
$lease = $null
try {
    try {
        $lease = [IO.File]::Open((Join-Path $directory 'service.lock'), [IO.FileMode]::OpenOrCreate,
            [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
    } catch {
        throw 'State directory is in use. Stop the development LockService console with Ctrl+C, then run recovery again. No account was changed.'
    }
    $account = Get-ValidatedTarget
    if ($account.SID.Value -ne $initial.SID.Value) { throw 'Target SID changed during recovery. No account was changed.' }
    $stateFile = Join-Path $directory 'state.json'
    if (Test-Path -LiteralPath $stateFile) {
        $saved = $null
        try { $saved = Get-Content -LiteralPath $stateFile -Raw | ConvertFrom-Json }
        catch { Write-Host 'State is corrupt. Recovery will use only the validated configured account.' }
        if ($saved -and $saved.PSObject.Properties['targetUsername'] -and $saved.targetUsername -and $saved.targetUsername -ne $target) {
            throw 'Persisted username conflicts with configuration. Restore the original target configuration and review the state before recovery.'
        }
        if ($saved -and $saved.PSObject.Properties['targetSid'] -and $saved.targetSid -and $saved.targetSid -ne $account.SID.Value) {
            throw 'Persisted SID conflicts with the configured account. Manual administrator review is required.'
        }
    }
    if (-not $account.Enabled) {
        Write-Host "Enabling ONLY $target"
        Enable-LocalUser -SID $account.SID -ErrorAction Stop
    } else { Write-Host "$target is already enabled; no enable operation needed." }
    $verified = Get-LocalUser -SID $account.SID -ErrorAction Stop
    if (-not $verified.Enabled) { throw 'Account enable verification failed. State was retained.' }
    Write-Host "Verified $target is enabled."
    if (Test-Path -LiteralPath $stateFile) {
        $backup = Join-Path $directory ('state.recovered.' + [DateTime]::UtcNow.ToString('yyyyMMddTHHmmssfffffffZ') + '.json')
        # Both absolute paths are children of the explicitly configured state directory.
        if ([IO.Path]::GetDirectoryName($backup).TrimEnd('\') -ne $directory.TrimEnd('\')) { throw 'Invalid backup path.' }
        Write-Host "Archiving active state to $backup"
        Move-Item -LiteralPath $stateFile -Destination $backup -ErrorAction Stop
    } else { Write-Host 'No active state file exists.' }
    try {
        Write-FocusLockRecoveryAudit -StateDirectory $directory -ReasonCode 'AdminRecoveryScript'
    } catch {
        Write-Warning "Recovery succeeded, but writing the chained security audit entries failed: $($_.Exception.Message)"
    }
    Write-Host 'Recovery completed. The service remains stopped. Review configuration before restarting it.'
} finally { if ($lease) { $lease.Dispose() } }

#Requires -Version 5.1
#Requires -RunAsAdministrator
[CmdletBinding(SupportsShouldProcess = $true)]
param(
    [string]$ServiceName = 'FocusLock',
    [string]$StateDirectory = (Join-Path $env:ProgramData 'FocusLock'),
    [string]$ConfigurationPath = '',
    [switch]$RecoverTarget,
    [switch]$Force,
    [switch]$RemoveState
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if (-not [Environment]::Is64BitProcess) {
    throw 'Run Uninstall-FocusLockService.ps1 from 64-bit Windows PowerShell.'
}

function Assert-AbsolutePath {
    param([Parameter(Mandatory)][string]$Path, [Parameter(Mandatory)][string]$Name)
    $expanded = [Environment]::ExpandEnvironmentVariables($Path)
    if ([string]::IsNullOrWhiteSpace($expanded) -or
        -not [IO.Path]::IsPathRooted($expanded) -or
        $expanded -notmatch '^([A-Za-z]:[\\/]|\\\\[^\\/]+[\\/][^\\/]+)') {
        throw "$Name must be a fully-qualified absolute path."
    }
    return [IO.Path]::GetFullPath($expanded)
}

function Get-BooleanProperty {
    param([object]$Object, [Parameter(Mandatory)][string]$PropertyName)
    if ($null -eq $Object) { return $false }
    $prop = $Object.PSObject.Properties[$PropertyName]
    if ($null -eq $prop -or $null -eq $prop.Value) { return $false }
    return [bool]$prop.Value
}

function Resolve-RecoveryConfigPath {
    param([string]$ExplicitPath, [string]$InstalledServiceName)
    if (-not [string]::IsNullOrWhiteSpace($ExplicitPath)) {
        return (Resolve-Path -LiteralPath $ExplicitPath).Path
    }

    try {
        $cimService = Get-CimInstance -ClassName Win32_Service -Filter "Name='$InstalledServiceName'" -ErrorAction SilentlyContinue
        if ($null -ne $cimService -and -not [string]::IsNullOrWhiteSpace($cimService.PathName)) {
            $rawPath = $cimService.PathName.Trim()
            if ($rawPath.StartsWith('"')) {
                $closingQuote = $rawPath.IndexOf('"', 1)
                if ($closingQuote -gt 1) { $rawPath = $rawPath.Substring(1, $closingQuote - 1) }
            } else {
                $firstSpace = $rawPath.IndexOf(' ')
                if ($firstSpace -gt 0) { $rawPath = $rawPath.Substring(0, $firstSpace) }
            }
            if (Test-Path -LiteralPath $rawPath -PathType Leaf) {
                $binaryDir = Split-Path -Path $rawPath -Parent
                $localOverride = Join-Path $binaryDir 'appsettings.Local.json'
                if (Test-Path -LiteralPath $localOverride -PathType Leaf) { return $localOverride }
                $baseConfig = Join-Path $binaryDir 'appsettings.json'
                if (Test-Path -LiteralPath $baseConfig -PathType Leaf) { return $baseConfig }
            }
        }
    } catch { }

    $fallback = Join-Path $PSScriptRoot '..\LockService\appsettings.json'
    if (Test-Path -LiteralPath $fallback -PathType Leaf) {
        return (Resolve-Path -LiteralPath $fallback).Path
    }
    return ''
}

if ([string]::IsNullOrWhiteSpace($ServiceName) -or $ServiceName -notmatch '^[A-Za-z0-9_-]{1,64}$') {
    throw 'ServiceName must contain 1 to 64 alphanumeric, hyphen, or underscore characters.'
}

$resolvedStateDirectory = Assert-AbsolutePath -Path $StateDirectory -Name 'StateDirectory'
$stateFile = Join-Path $resolvedStateDirectory 'state.json'

if (Test-Path -LiteralPath $stateFile -PathType Leaf) {
    $savedState = $null
    $parseFailed = $false
    try {
        $savedState = Get-Content -LiteralPath $stateFile -Raw | ConvertFrom-Json
    } catch {
        $parseFailed = $true
        Write-Warning "State file '$stateFile' could not be parsed as JSON. Review target account status before removing FocusLock."
    }

    $accountDisabledByFocusLock = Get-BooleanProperty -Object $savedState -PropertyName 'accountDisabledByFocusLock'
    $disablePending = Get-BooleanProperty -Object $savedState -PropertyName 'disablePending'
    $hasActiveOwnedLock = $accountDisabledByFocusLock -or $disablePending

    if ($hasActiveOwnedLock -or $parseFailed) {
        if ($RecoverTarget) {
            $recoveryScript = Join-Path $PSScriptRoot 'Recover-TargetAccount.ps1'
            if (-not (Test-Path -LiteralPath $recoveryScript -PathType Leaf)) {
                throw "Recovery script not found at '$recoveryScript'."
            }
            $recoveryConfig = Resolve-RecoveryConfigPath -ExplicitPath $ConfigurationPath -InstalledServiceName $ServiceName
            if ($PSCmdlet.ShouldProcess($ServiceName, 'Run Recover-TargetAccount.ps1 before uninstalling FocusLock')) {
                Write-Host 'Active FocusLock-owned enforcement state detected. Running Recover-TargetAccount.ps1 first...'
                $recoveryParams = @{
                    StateDirectory = $resolvedStateDirectory
                    Environment    = 'Production'
                }
                if (-not [string]::IsNullOrWhiteSpace($recoveryConfig)) {
                    $recoveryParams['ConfigurationPath'] = $recoveryConfig
                }
                & $recoveryScript @recoveryParams
                if (Test-Path -LiteralPath $stateFile -PathType Leaf) {
                    throw "Recovery did not archive '$stateFile'. Aborting uninstall so the target account is not left locked."
                }
            }
        } elseif ($Force) {
            Write-Warning "WARNING: Active FocusLock-owned account lock detected in '$stateFile' (accountDisabledByFocusLock=$accountDisabledByFocusLock, disablePending=$disablePending). Proceeding only because -Force was explicitly specified. The target account may remain disabled until Recover-TargetAccount.ps1 or Enable-LocalUser is run."
        } else {
            throw "Refusing to uninstall '$ServiceName' while an active enforced account lock exists in '$stateFile' (accountDisabledByFocusLock=$accountDisabledByFocusLock, disablePending=$disablePending). Re-run with -RecoverTarget to re-enable the target account first, or pass -Force to override."
        }
    }
}

$service = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if ($null -eq $service) {
    Write-Host "Windows Service '$ServiceName' is not installed."
} else {
    if ($service.Status -ne 'Stopped') {
        if ($PSCmdlet.ShouldProcess($ServiceName, 'Stop FocusLock Windows Service')) {
            Write-Host "Stopping service '$ServiceName'..."
            Stop-Service -Name $ServiceName -ErrorAction Stop
            $service.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(30))
        }
    }

    if ($PSCmdlet.ShouldProcess($ServiceName, 'Delete FocusLock Windows Service registration')) {
        $proc = Start-Process -FilePath 'sc.exe' -ArgumentList "delete $ServiceName" -NoNewWindow -Wait -PassThru
        if ($proc.ExitCode -ne 0) {
            throw "sc.exe delete $ServiceName failed with exit code $($proc.ExitCode)."
        }
        Write-Host "Removed Windows Service '$ServiceName'."
    }
}

if ($RemoveState) {
    $root = [IO.Path]::GetPathRoot($resolvedStateDirectory)
    if ($resolvedStateDirectory.TrimEnd('\') -eq $root.TrimEnd('\')) {
        throw "Refusing to delete root directory '$resolvedStateDirectory'."
    }
    if (Test-Path -LiteralPath $resolvedStateDirectory) {
        if ($PSCmdlet.ShouldProcess($resolvedStateDirectory, 'Remove FocusLock state and audit directory')) {
            Remove-Item -LiteralPath $resolvedStateDirectory -Recurse -Force -ErrorAction Stop
            Write-Host "Removed state directory: $resolvedStateDirectory"
        }
    }
} else {
    Write-Host "Preserved state and audit logs in: $resolvedStateDirectory (pass -RemoveState to delete)."
}

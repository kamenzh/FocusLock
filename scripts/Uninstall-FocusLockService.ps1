#Requires -Version 5.1
#Requires -RunAsAdministrator
[CmdletBinding(SupportsShouldProcess = $true)]
param(
    [string]$ServiceName = 'FocusLock',
    [string]$StateDirectory = '',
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

function Get-JsonSectionValue {
    param([object]$Object, [string]$Section, [string]$Property)
    if ($null -eq $Object) { return $null }
    $sectionProp = $Object.PSObject.Properties[$Section]
    if ($null -eq $sectionProp -or $null -eq $sectionProp.Value) { return $null }
    $valueProp = $sectionProp.Value.PSObject.Properties[$Property]
    if ($null -eq $valueProp) { return $null }
    return $valueProp.Value
}

function Resolve-InstalledServiceBinaryDirectory {
    param([Parameter(Mandatory)][string]$InstalledServiceName)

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
            $expandedPath = [Environment]::ExpandEnvironmentVariables($rawPath)
            if (Test-Path -LiteralPath $expandedPath -PathType Leaf) {
                return (Split-Path -Path $expandedPath -Parent)
            }
        }
    } catch { }

    return ''
}

function Resolve-EffectiveUninstallConfig {
    param(
        [string]$ExplicitConfigPath = '',
        [string]$InstalledServiceName = 'FocusLock',
        [string]$ExplicitStateDirectory = ''
    )

    $configDir = ''
    $explicitCustomFile = ''

    if (-not [string]::IsNullOrWhiteSpace($ExplicitConfigPath)) {
        $resolvedExplicit = (Resolve-Path -LiteralPath $ExplicitConfigPath -ErrorAction Stop).Path
        if (Test-Path -LiteralPath $resolvedExplicit -PathType Container) {
            $configDir = $resolvedExplicit
        } else {
            $configDir = Split-Path -Path $resolvedExplicit -Parent
            $leaf = Split-Path -Path $resolvedExplicit -Leaf
            if ($leaf -ine 'appsettings.json' -and
                $leaf -ine 'appsettings.Production.json' -and
                $leaf -ine 'appsettings.Local.json') {
                $explicitCustomFile = $resolvedExplicit
            }
        }
    } else {
        $configDir = Resolve-InstalledServiceBinaryDirectory -InstalledServiceName $InstalledServiceName
        if ([string]::IsNullOrWhiteSpace($configDir)) {
            $fallbackDir = Join-Path $PSScriptRoot '..\LockService'
            if (Test-Path -LiteralPath $fallbackDir -PathType Container) {
                $configDir = (Resolve-Path -LiteralPath $fallbackDir).Path
            }
        }
    }

    # Exact LockService Program.cs precedence:
    # appsettings.json -> appsettings.Production.json -> appsettings.Local.json -> Env:Service__StateDirectory -> -StateDirectory
    $effectiveStateDir = '%ProgramData%\FocusLock'
    if (-not [string]::IsNullOrWhiteSpace($configDir)) {
        $layerFiles = New-Object 'System.Collections.Generic.List[string]'
        $layerFiles.Add((Join-Path $configDir 'appsettings.json'))
        $layerFiles.Add((Join-Path $configDir 'appsettings.Production.json'))
        $layerFiles.Add((Join-Path $configDir 'appsettings.Local.json'))
        if (-not [string]::IsNullOrWhiteSpace($explicitCustomFile)) {
            $layerFiles.Add($explicitCustomFile)
        }

        foreach ($layerPath in $layerFiles) {
            if (-not (Test-Path -LiteralPath $layerPath -PathType Leaf)) { continue }
            $layerJson = Get-Content -LiteralPath $layerPath -Raw | ConvertFrom-Json
            $stateVal = Get-JsonSectionValue -Object $layerJson -Section 'Service' -Property 'StateDirectory'
            if ($null -ne $stateVal -and -not [string]::IsNullOrWhiteSpace([string]$stateVal)) {
                $effectiveStateDir = [string]$stateVal
            }
        }
    }

    if (Test-Path Env:Service__StateDirectory) {
        if (-not [string]::IsNullOrWhiteSpace($env:Service__StateDirectory)) {
            $effectiveStateDir = $env:Service__StateDirectory
        }
    }
    if (-not [string]::IsNullOrWhiteSpace($ExplicitStateDirectory)) {
        $effectiveStateDir = $ExplicitStateDirectory
    }

    $resolvedStateDir = Assert-AbsolutePath -Path $effectiveStateDir -Name 'StateDirectory'

    $recoveryConfigPath = ''
    if (-not [string]::IsNullOrWhiteSpace($ExplicitConfigPath)) {
        $recoveryConfigPath = (Resolve-Path -LiteralPath $ExplicitConfigPath -ErrorAction Stop).Path
    } elseif (-not [string]::IsNullOrWhiteSpace($configDir)) {
        $baseFile = Join-Path $configDir 'appsettings.json'
        $localFile = Join-Path $configDir 'appsettings.Local.json'
        if (Test-Path -LiteralPath $baseFile -PathType Leaf) {
            $recoveryConfigPath = $baseFile
        } elseif (Test-Path -LiteralPath $localFile -PathType Leaf) {
            $recoveryConfigPath = $localFile
        } else {
            $recoveryConfigPath = $configDir
        }
    }

    return [pscustomobject]@{
        ConfigDirectory    = $configDir
        RecoveryConfigPath = $recoveryConfigPath
        StateDirectory     = $resolvedStateDir
    }
}

function Restore-ServiceIfPreviouslyRunning {
    param(
        [Parameter(Mandatory)][string]$Name,
        [bool]$WasRunning
    )
    if (-not $WasRunning) { return }
    try {
        Write-Host "Restarting service '$Name' so scheduled/timer expiration recovery remains active..."
        Start-Service -Name $Name -ErrorAction Stop
        $restarted = Get-Service -Name $Name -ErrorAction Stop
        $restarted.WaitForStatus('Running', [TimeSpan]::FromSeconds(30))
    } catch {
        Write-Warning "Failed to restart service '$Name' after aborting uninstall: $($_.Exception.Message)"
    }
}

if ([string]::IsNullOrWhiteSpace($ServiceName) -or $ServiceName -notmatch '^[A-Za-z0-9_-]{1,64}$') {
    throw 'ServiceName must contain 1 to 64 alphanumeric, hyphen, or underscore characters.'
}

# Resolve effective StateDirectory & config path via CIM/WMI BEFORE modifying/deleting the service.
$effectiveConfig = Resolve-EffectiveUninstallConfig `
    -ExplicitConfigPath $ConfigurationPath `
    -InstalledServiceName $ServiceName `
    -ExplicitStateDirectory $StateDirectory

$resolvedStateDirectory = $effectiveConfig.StateDirectory
$recoveryConfigPath = $effectiveConfig.RecoveryConfigPath
$stateFile = Join-Path $resolvedStateDirectory 'state.json'

Write-Host "Uninstalling FocusLock Windows Service '$ServiceName'"
Write-Host "  Resolved StateDirectory: $resolvedStateDirectory"
if (-not [string]::IsNullOrWhiteSpace($recoveryConfigPath)) {
    Write-Host "  Resolved ConfigPath:     $recoveryConfigPath"
}

$service = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
$serviceWasRunning = $false

# 1. STOP the service FIRST so it cannot mutate state.json or disable the target account concurrently.
if ($null -ne $service) {
    $serviceWasRunning = ($service.Status -ne 'Stopped' -and $service.Status -ne 'StopPending')
    if ($service.Status -ne 'Stopped') {
        if ($PSCmdlet.ShouldProcess($ServiceName, 'Stop FocusLock Windows Service before inspecting enforcement state')) {
            Write-Host "Stopping service '$ServiceName'..."
            Stop-Service -Name $ServiceName -ErrorAction Stop
            $service.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(30))
        }
    }
}

# 2. Acquire the exclusive service.lock lease on the resolved StateDirectory, then inspect state.json under the lease.
$accountDisabledByFocusLock = $false
$disablePending = $false
$parseFailed = $false
$hasActiveOwnedLock = $false

if (Test-Path -LiteralPath $resolvedStateDirectory -PathType Container) {
    $lease = $null
    try {
        if (-not $WhatIfPreference) {
            try {
                $lease = [IO.File]::Open(
                    (Join-Path $resolvedStateDirectory 'service.lock'),
                    [IO.FileMode]::OpenOrCreate,
                    [IO.FileAccess]::ReadWrite,
                    [IO.FileShare]::None)
            } catch {
                Restore-ServiceIfPreviouslyRunning -Name $ServiceName -WasRunning $serviceWasRunning
                throw "State directory '$resolvedStateDirectory' is still locked by another process. Stop all FocusLock instances before uninstalling."
            }
        }

        if (Test-Path -LiteralPath $stateFile -PathType Leaf) {
            $savedState = $null
            try {
                $savedState = Get-Content -LiteralPath $stateFile -Raw | ConvertFrom-Json
            } catch {
                $parseFailed = $true
                Write-Warning "State file '$stateFile' could not be parsed as JSON. Review target account status before removing FocusLock."
            }

            $accountDisabledByFocusLock = Get-BooleanProperty -Object $savedState -PropertyName 'accountDisabledByFocusLock'
            $disablePending = Get-BooleanProperty -Object $savedState -PropertyName 'disablePending'
            $hasActiveOwnedLock = $accountDisabledByFocusLock -or $disablePending
        }
    } finally {
        if ($null -ne $lease) {
            $lease.Dispose()
            $lease = $null
        }
    }
}

# 3. Handle active FocusLock-owned account lock after releasing the lease.
if ($hasActiveOwnedLock -or $parseFailed) {
    if ($RecoverTarget) {
        $recoveryScript = Join-Path $PSScriptRoot 'Recover-TargetAccount.ps1'
        if (-not (Test-Path -LiteralPath $recoveryScript -PathType Leaf)) {
            Restore-ServiceIfPreviouslyRunning -Name $ServiceName -WasRunning $serviceWasRunning
            throw "Recovery script not found at '$recoveryScript'."
        }
        if ($PSCmdlet.ShouldProcess($ServiceName, 'Run Recover-TargetAccount.ps1 before deleting FocusLock service')) {
            Write-Host 'Active FocusLock-owned enforcement state detected. Running Recover-TargetAccount.ps1 before deleting service...'
            $recoveryParams = @{
                Environment    = 'Production'
                ServiceName    = $ServiceName
                StateDirectory = $resolvedStateDirectory
            }
            if (-not [string]::IsNullOrWhiteSpace($recoveryConfigPath)) {
                $recoveryParams['ConfigurationPath'] = $recoveryConfigPath
            }
            & $recoveryScript @recoveryParams
            if (Test-Path -LiteralPath $stateFile -PathType Leaf) {
                throw "Recovery did not archive '$stateFile'. Aborting uninstall so the target account is not left locked."
            }
        }
    } elseif ($Force) {
        Write-Warning "WARNING: Active FocusLock-owned account lock detected in '$stateFile' (accountDisabledByFocusLock=$accountDisabledByFocusLock, disablePending=$disablePending). Proceeding only because -Force was explicitly specified. The target account may remain disabled until Recover-TargetAccount.ps1 or Enable-LocalUser is run."
    } else {
        if (-not $WhatIfPreference) {
            Restore-ServiceIfPreviouslyRunning -Name $ServiceName -WasRunning $serviceWasRunning
        }
        throw "Refusing to uninstall '$ServiceName' while an active enforced account lock exists in '$stateFile' (accountDisabledByFocusLock=$accountDisabledByFocusLock, disablePending=$disablePending). Re-run with -RecoverTarget to re-enable the target account first, or pass -Force to override."
    }
}

# 4. Delete the Windows Service registration.
if ($null -eq $service) {
    Write-Host "Windows Service '$ServiceName' is not installed."
} else {
    if ($PSCmdlet.ShouldProcess($ServiceName, 'Delete FocusLock Windows Service registration')) {
        $proc = Start-Process -FilePath 'sc.exe' -ArgumentList "delete $ServiceName" -NoNewWindow -Wait -PassThru
        if ($proc.ExitCode -ne 0) {
            throw "sc.exe delete $ServiceName failed with exit code $($proc.ExitCode)."
        }
        Write-Host "Removed Windows Service '$ServiceName'."
    }
}

# 5. Optionally delete state directory.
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

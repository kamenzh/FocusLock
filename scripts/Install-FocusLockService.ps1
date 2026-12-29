#Requires -Version 5.1
#Requires -RunAsAdministrator
[CmdletBinding(SupportsShouldProcess = $true)]
param(
    [string]$BinaryPath = '',
    [string]$ServiceName = 'FocusLock',
    [string]$StateDirectory = (Join-Path $env:ProgramData 'FocusLock'),
    [string]$SecretDirectory = (Join-Path $env:ProgramData 'FocusLock\Secrets'),
    [string]$TargetUsername = '',
    [string]$RecoveryAdminUsername = '',
    [switch]$EnableEnforcement,
    [bool]$DryRun = $true,
    [ValidateRange(0, 600)][int]$GracePeriodSeconds = 60,
    [bool]$EnableNamedPipe = $true,
    [switch]$GenerateSecret
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if (-not [Environment]::Is64BitProcess) {
    throw 'Run Install-FocusLockService.ps1 from 64-bit Windows PowerShell.'
}

Add-Type -AssemblyName System.Security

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

function Assert-ValidLocalUsername {
    param([string]$Username, [Parameter(Mandatory)][string]$Name)
    if ([string]::IsNullOrWhiteSpace($Username)) { return }
    if ($Username -ne $Username.Trim() -or $Username.Length -gt 20 -or
        $Username.EndsWith('.') -or $Username -match '[\\/"\[\]:|<>+=;,?*@\x00-\x1f]') {
        throw "$Name must be a single unqualified local Windows username."
    }
}

function Set-RestrictedDirectoryAcl {
    param(
        [Parameter(Mandatory)][string]$DirectoryPath,
        [bool]$IncludeCurrentUser = $false
    )
    [IO.Directory]::CreateDirectory($DirectoryPath) | Out-Null
    $systemSid = New-Object Security.Principal.SecurityIdentifier 'S-1-5-18'
    $adminSid = New-Object Security.Principal.SecurityIdentifier 'S-1-5-32-544'

    $acl = Get-Acl -LiteralPath $DirectoryPath
    $currentOwnerSid = $null
    try { $currentOwnerSid = $acl.GetOwner([Security.Principal.SecurityIdentifier]) } catch { }
    if ($currentOwnerSid -ne $adminSid -and $currentOwnerSid -ne $systemSid) {
        $acl.SetOwner($adminSid)
    }
    $acl.SetAccessRuleProtection($true, $false)
    foreach ($existing in @($acl.GetAccessRules($true, $false, [Security.Principal.SecurityIdentifier]))) {
        [void]$acl.RemoveAccessRuleSpecific($existing)
    }

    $allowedSids = New-Object 'System.Collections.Generic.List[Security.Principal.SecurityIdentifier]'
    if ($IncludeCurrentUser) {
        $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
        if ($null -ne $identity.User) {
            $allowedSids.Add($identity.User)
        }
    }
    $allowedSids.Add($systemSid)
    $allowedSids.Add($adminSid)

    $seen = @{}
    foreach ($sid in $allowedSids) {
        if ($seen.ContainsKey($sid.Value)) { continue }
        $seen[$sid.Value] = $true
        $rule = New-Object Security.AccessControl.FileSystemAccessRule(
            $sid, 'FullControl', 'ContainerInherit,ObjectInherit', 'None', 'Allow')
        $acl.AddAccessRule($rule)
    }
    Set-Acl -LiteralPath $DirectoryPath -AclObject $acl
}

function Invoke-ScCommand {
    param([Parameter(Mandatory)][string]$Arguments, [Parameter(Mandatory)][string]$Operation)
    $proc = Start-Process -FilePath 'sc.exe' -ArgumentList $Arguments -NoNewWindow -Wait -PassThru
    if ($proc.ExitCode -ne 0) {
        throw "sc.exe $Operation failed with exit code $($proc.ExitCode)."
    }
}

if ([string]::IsNullOrWhiteSpace($ServiceName) -or $ServiceName -notmatch '^[A-Za-z0-9_-]{1,64}$') {
    throw 'ServiceName must contain 1 to 64 alphanumeric, hyphen, or underscore characters.'
}

Assert-ValidLocalUsername -Username $TargetUsername -Name 'TargetUsername'
Assert-ValidLocalUsername -Username $RecoveryAdminUsername -Name 'RecoveryAdminUsername'
if ($EnableEnforcement -and [string]::IsNullOrWhiteSpace($TargetUsername)) {
    throw 'Specify -TargetUsername when -EnableEnforcement is enabled.'
}
if (-not [string]::IsNullOrWhiteSpace($TargetUsername) -and
    -not [string]::IsNullOrWhiteSpace($RecoveryAdminUsername) -and
    $TargetUsername -eq $RecoveryAdminUsername) {
    throw 'TargetUsername and RecoveryAdminUsername cannot be the same account.'
}

if ([string]::IsNullOrWhiteSpace($BinaryPath)) {
    $repoRoot = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
    $candidates = @(
        (Join-Path $repoRoot 'LockService\bin\Release\net9.0-windows\win-x64\publish\LockService.exe'),
        (Join-Path $repoRoot 'LockService\bin\Release\net9.0-windows\publish\LockService.exe'),
        (Join-Path $repoRoot 'LockService\bin\Release\net9.0-windows\LockService.exe')
    )
    foreach ($candidate in $candidates) {
        if (Test-Path -LiteralPath $candidate -PathType Leaf) {
            $BinaryPath = $candidate
            break
        }
    }
    if ([string]::IsNullOrWhiteSpace($BinaryPath)) {
        throw "LockService.exe was not found in default Release/publish locations. Build or publish LockService first, or pass -BinaryPath."
    }
}

$resolvedBinaryPath = Assert-AbsolutePath -Path $BinaryPath -Name 'BinaryPath'
if (-not (Test-Path -LiteralPath $resolvedBinaryPath -PathType Leaf)) {
    throw "Service binary not found: $resolvedBinaryPath"
}
if ([IO.Path]::GetExtension($resolvedBinaryPath) -ine '.exe') {
    throw "Service binary must be an executable (.exe): $resolvedBinaryPath"
}

$resolvedStateDirectory = Assert-AbsolutePath -Path $StateDirectory -Name 'StateDirectory'
$resolvedSecretDirectory = Assert-AbsolutePath -Path $SecretDirectory -Name 'SecretDirectory'
$binaryDirectory = Split-Path -Path $resolvedBinaryPath -Parent
$localConfigPath = Join-Path $binaryDirectory 'appsettings.Local.json'
$serviceSecretPath = Join-Path $resolvedSecretDirectory 'service.secret.dpapi'

Write-Host "Installing FocusLock Windows Service '$ServiceName'"
Write-Host "  Binary:          $resolvedBinaryPath"
Write-Host "  StateDirectory:  $resolvedStateDirectory"
Write-Host "  SecretDirectory: $resolvedSecretDirectory"
Write-Host "  NamedPipe:       $EnableNamedPipe"
Write-Host "  GraceSeconds:    $GracePeriodSeconds"
Write-Host "  Enforcement:     $([bool]$EnableEnforcement) (DryRun: $DryRun)"

if ($PSCmdlet.ShouldProcess($resolvedStateDirectory, 'Create and restrict state directory ACL to SYSTEM and Administrators')) {
    Set-RestrictedDirectoryAcl -DirectoryPath $resolvedStateDirectory -IncludeCurrentUser $false
}

if ($PSCmdlet.ShouldProcess($resolvedSecretDirectory, 'Create and restrict secret directory ACL to SYSTEM and Administrators')) {
    Set-RestrictedDirectoryAcl -DirectoryPath $resolvedSecretDirectory -IncludeCurrentUser $false
}

$localConfig = [ordered]@{
    Authentication = [ordered]@{
        Scope      = 'LocalMachine'
        SecretFile = $serviceSecretPath
    }
    AccountEnforcement = [ordered]@{
        Enabled               = [bool]$EnableEnforcement
        TargetUsername        = $TargetUsername
        RecoveryAdminUsername = $RecoveryAdminUsername
        DryRun                = [bool]$DryRun
    }
    Service = [ordered]@{
        ListenAddress      = '127.0.0.1'
        Port               = 42831
        HttpEnabled        = $true
        NamedPipeEnabled   = [bool]$EnableNamedPipe
        NamedPipeName      = 'FocusLockControl'
        GracePeriodSeconds = $GracePeriodSeconds
        StateDirectory     = $resolvedStateDirectory
    }
}

if ($PSCmdlet.ShouldProcess($localConfigPath, 'Write service appsettings.Local.json')) {
    $json = $localConfig | ConvertTo-Json -Depth 6
    $tempConfigPath = "$localConfigPath.tmp"
    $utf8NoBom = New-Object Text.UTF8Encoding $false
    try {
        [IO.File]::WriteAllText($tempConfigPath, $json + "`r`n", $utf8NoBom)
        Move-Item -LiteralPath $tempConfigPath -Destination $localConfigPath -Force
        Write-Host "Wrote configuration: $localConfigPath"
    } finally {
        if (Test-Path -LiteralPath $tempConfigPath) { Remove-Item -LiteralPath $tempConfigPath -Force }
    }
}

if ($GenerateSecret) {
    $controllerSecretDir = Assert-AbsolutePath -Path (Join-Path $env:LOCALAPPDATA 'FocusLock\Secrets') -Name 'ControllerSecretDirectory'
    $controllerSecretPath = Join-Path $controllerSecretDir 'controller.secret.dpapi'

    if ($PSCmdlet.ShouldProcess($serviceSecretPath, 'Generate 32-byte shared secret and provision service (LocalMachine) and controller (CurrentUser) DPAPI files')) {
        $key = New-Object byte[] 32
        $rng = [Security.Cryptography.RandomNumberGenerator]::Create()
        try {
            $rng.GetBytes($key)
            $entropy = [Text.Encoding]::UTF8.GetBytes('FocusLock.SharedSecret.v1')

            $serviceProtected = [Security.Cryptography.ProtectedData]::Protect(
                $key, $entropy, [Security.Cryptography.DataProtectionScope]::LocalMachine)
            $serviceTemp = "$serviceSecretPath.tmp"
            try {
                [IO.File]::WriteAllBytes($serviceTemp, $serviceProtected)
                Move-Item -LiteralPath $serviceTemp -Destination $serviceSecretPath -Force
                Write-Host "Provisioned LocalMachine service secret: $serviceSecretPath"
            } finally {
                if (Test-Path -LiteralPath $serviceTemp) { Remove-Item -LiteralPath $serviceTemp -Force }
            }

            Set-RestrictedDirectoryAcl -DirectoryPath $controllerSecretDir -IncludeCurrentUser $true
            $controllerProtected = [Security.Cryptography.ProtectedData]::Protect(
                $key, $entropy, [Security.Cryptography.DataProtectionScope]::CurrentUser)
            $controllerTemp = "$controllerSecretPath.tmp"
            try {
                [IO.File]::WriteAllBytes($controllerTemp, $controllerProtected)
                Move-Item -LiteralPath $controllerTemp -Destination $controllerSecretPath -Force
                Write-Host "Provisioned CurrentUser controller secret: $controllerSecretPath"
            } finally {
                if (Test-Path -LiteralPath $controllerTemp) { Remove-Item -LiteralPath $controllerTemp -Force }
            }
        } finally {
            [Array]::Clear($key, 0, $key.Length)
            $rng.Dispose()
        }
    }
}

$existingService = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if ($PSCmdlet.ShouldProcess($ServiceName, 'Register/update FocusLock Windows Service and configure SCM crash recovery')) {
    if ($null -ne $existingService) {
        if ($existingService.Status -ne 'Stopped') {
            Write-Host "Stopping existing service '$ServiceName' before updating..."
            Stop-Service -Name $ServiceName -ErrorAction Stop
            $existingService.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(30))
        }
        Invoke-ScCommand -Arguments "config $ServiceName binPath= `"\`"$resolvedBinaryPath\`"`" start= auto obj= LocalSystem" -Operation 'config'
    } else {
        Invoke-ScCommand -Arguments "create $ServiceName binPath= `"\`"$resolvedBinaryPath\`"`" start= auto obj= LocalSystem DisplayName= `"FocusLock`"" -Operation 'create'
    }

    Invoke-ScCommand -Arguments "description $ServiceName `"FocusLock timed local Windows account restriction service.`"" -Operation 'description'
    Invoke-ScCommand -Arguments "failure $ServiceName reset= 86400 actions= restart/5000/restart/15000/restart/60000" -Operation 'failure'
    Invoke-ScCommand -Arguments "failureflag $ServiceName 1" -Operation 'failureflag'
}

if ($PSCmdlet.ShouldProcess($ServiceName, 'Start FocusLock service and verify /api/health')) {
    Start-Service -Name $ServiceName -ErrorAction Stop
    $service = Get-Service -Name $ServiceName -ErrorAction Stop
    $service.WaitForStatus('Running', [TimeSpan]::FromSeconds(30))

    $healthUri = 'http://127.0.0.1:42831/api/health'
    $healthy = $false
    for ($attempt = 1; $attempt -le 10; $attempt++) {
        try {
            $response = Invoke-RestMethod -Uri $healthUri -Method Get -TimeoutSec 3 -ErrorAction Stop
            if ($null -ne $response -and $response.status -eq 'ok') {
                $healthy = $true
                break
            }
        } catch {
            Start-Sleep -Milliseconds 500
        }
    }

    if ($healthy) {
        Write-Host "FocusLock service '$ServiceName' is running and healthy ($healthUri)."
    } else {
        Write-Warning "FocusLock service '$ServiceName' started, but $healthUri did not respond within the check window. Inspect Windows Event Log (Application / source FocusLock)."
    }
}

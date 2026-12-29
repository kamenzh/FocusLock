#Requires -Version 5.1
#Requires -RunAsAdministrator
[CmdletBinding(SupportsShouldProcess = $true)]
param(
    [string]$BinaryPath = '',
    [string]$SourceDirectory = '',
    [string]$InstallDirectory = (Join-Path $env:ProgramFiles 'FocusLock'),
    [switch]$InPlace,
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

function Assert-NotReparsePoint {
    param([Parameter(Mandatory)][string]$Path, [Parameter(Mandatory)][string]$Label)
    if (-not (Test-Path -LiteralPath $Path)) { return }
    $attrs = [IO.File]::GetAttributes($Path)
    if (($attrs -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
        throw "Refusing to use reparse point / symbolic link for $Label`: $Path"
    }
}

function Set-RestrictedDirectoryAcl {
    param(
        [Parameter(Mandatory)][string]$DirectoryPath,
        [bool]$IncludeCurrentUser = $false
    )
    [IO.Directory]::CreateDirectory($DirectoryPath) | Out-Null
    Assert-NotReparsePoint -Path $DirectoryPath -Label 'RestrictedDirectory'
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

function Set-ServiceInstallDirectoryAcl {
    param([Parameter(Mandatory)][string]$DirectoryPath)

    [IO.Directory]::CreateDirectory($DirectoryPath) | Out-Null
    Assert-NotReparsePoint -Path $DirectoryPath -Label 'InstallDirectory'

    $systemSid = New-Object Security.Principal.SecurityIdentifier 'S-1-5-18'
    $adminSid = New-Object Security.Principal.SecurityIdentifier 'S-1-5-32-544'
    $usersSid = New-Object Security.Principal.SecurityIdentifier 'S-1-5-32-545'

    $acl = Get-Acl -LiteralPath $DirectoryPath
    $acl.SetOwner($adminSid)
    $acl.SetAccessRuleProtection($true, $false)
    foreach ($existing in @($acl.GetAccessRules($true, $false, [Security.Principal.SecurityIdentifier]))) {
        [void]$acl.RemoveAccessRuleSpecific($existing)
    }

    $acl.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule(
        $systemSid, 'FullControl', 'ContainerInherit,ObjectInherit', 'None', 'Allow')))
    $acl.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule(
        $adminSid, 'FullControl', 'ContainerInherit,ObjectInherit', 'None', 'Allow')))
    $acl.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule(
        $usersSid, 'ReadAndExecute', 'ContainerInherit,ObjectInherit', 'None', 'Allow')))
    Set-Acl -LiteralPath $DirectoryPath -AclObject $acl

    # Reset child ownership and explicit ACLs so all staged files inherit strict admin-only write ACLs.
    $children = @(Get-ChildItem -LiteralPath $DirectoryPath -Recurse -Force -ErrorAction Stop)
    foreach ($child in $children) {
        Assert-NotReparsePoint -Path $child.FullName -Label 'InstalledFile'
        $childAcl = Get-Acl -LiteralPath $child.FullName
        $childAcl.SetOwner($adminSid)
        $childAcl.SetAccessRuleProtection($false, $false)
        foreach ($existing in @($childAcl.GetAccessRules($true, $false, [Security.Principal.SecurityIdentifier]))) {
            [void]$childAcl.RemoveAccessRuleSpecific($existing)
        }
        Set-Acl -LiteralPath $child.FullName -AclObject $childAcl
    }
}

function Set-RestrictedFileAcl {
    param([Parameter(Mandatory)][string]$FilePath)

    Assert-NotReparsePoint -Path $FilePath -Label 'RestrictedFile'
    $systemSid = New-Object Security.Principal.SecurityIdentifier 'S-1-5-18'
    $adminSid = New-Object Security.Principal.SecurityIdentifier 'S-1-5-32-544'

    $acl = Get-Acl -LiteralPath $FilePath
    $acl.SetOwner($adminSid)
    $acl.SetAccessRuleProtection($true, $false)
    foreach ($existing in @($acl.GetAccessRules($true, $false, [Security.Principal.SecurityIdentifier]))) {
        [void]$acl.RemoveAccessRuleSpecific($existing)
    }
    $acl.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule(
        $systemSid, 'FullControl', 'None', 'None', 'Allow')))
    $acl.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule(
        $adminSid, 'FullControl', 'None', 'None', 'Allow')))
    Set-Acl -LiteralPath $FilePath -AclObject $acl
}

function Assert-PathNonAdminNonWritable {
    param(
        [Parameter(Mandatory)][string]$Path,
        [Parameter(Mandatory)][string]$Label
    )

    if (-not (Test-Path -LiteralPath $Path)) {
        throw "Expected $Label does not exist: $Path"
    }
    Assert-NotReparsePoint -Path $Path -Label $Label

    $systemSid = 'S-1-5-18'
    $adminSid = 'S-1-5-32-544'
    $trustedInstallerSid = 'S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464'

    $acl = Get-Acl -LiteralPath $Path
    $ownerSid = $null
    try {
        $ownerSid = $acl.GetOwner([Security.Principal.SecurityIdentifier]).Value
    } catch {
        throw "Unable to verify owner of $Label ($Path): $($_.Exception.Message)"
    }

    if ($ownerSid -ne $adminSid -and $ownerSid -ne $systemSid -and $ownerSid -ne $trustedInstallerSid) {
        throw "Refusing to register LocalSystem service: $Label '$Path' is owned by non-administrative principal '$ownerSid' (must be BUILTIN\Administrators or SYSTEM)."
    }

    # Bitmask covering any file/dir write, append, create, delete, permission change, ownership take, or generic write/all.
    [int64]$dangerousRightsMask = (
        0x00000002 -bor # WriteData / CreateFiles
        0x00000004 -bor # AppendData / CreateDirectories
        0x00000010 -bor # WriteExtendedAttributes
        0x00000040 -bor # DeleteSubdirectoriesAndFiles
        0x00000100 -bor # WriteAttributes
        0x00010000 -bor # Delete
        0x00040000 -bor # ChangePermissions (WRITE_DAC)
        0x00080000 -bor # TakeOwnership (WRITE_OWNER)
        0x10000000 -bor # GenericAll
        0x40000000      # GenericWrite
    )

    $rules = @($acl.GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier]))
    foreach ($rule in $rules) {
        if ($rule.AccessControlType -ne [Security.AccessControl.AccessControlType]::Allow) {
            continue
        }
        $sid = $rule.IdentityReference.Value
        if ($sid -eq $systemSid -or $sid -eq $adminSid -or $sid -eq $trustedInstallerSid) {
            continue
        }

        [int64]$rawRights = ([int64][int]$rule.FileSystemRights) -band 0xFFFFFFFF
        if (($rawRights -band $dangerousRightsMask) -ne 0) {
            throw "Refusing to register LocalSystem service: $Label '$Path' grants write/modify/admin permissions ($($rule.FileSystemRights)) to non-administrative principal '$sid'."
        }
    }
}

function Assert-ServiceInstallSecurity {
    param(
        [Parameter(Mandatory)][string]$InstallDirectory,
        [Parameter(Mandatory)][string]$BinaryPath,
        [string]$ConfigPath = ''
    )

    Assert-PathNonAdminNonWritable -Path $InstallDirectory -Label 'InstallDirectory'
    Assert-PathNonAdminNonWritable -Path $BinaryPath -Label 'ServiceBinary'

    $binaries = @(Get-ChildItem -LiteralPath $InstallDirectory -Recurse -File -ErrorAction Stop |
        Where-Object { $_.Extension -ieq '.exe' -or $_.Extension -ieq '.dll' })
    foreach ($bin in $binaries) {
        Assert-PathNonAdminNonWritable -Path $bin.FullName -Label "InstalledBinary($($bin.Name))"
    }

    if (-not [string]::IsNullOrWhiteSpace($ConfigPath) -and (Test-Path -LiteralPath $ConfigPath -PathType Leaf)) {
        Assert-PathNonAdminNonWritable -Path $ConfigPath -Label 'LocalConfiguration'
    }
}

function Copy-PublishedApplicationFiles {
    param(
        [Parameter(Mandatory)][string]$SourceDir,
        [Parameter(Mandatory)][string]$DestinationDir
    )

    [IO.Directory]::CreateDirectory($DestinationDir) | Out-Null
    Assert-NotReparsePoint -Path $DestinationDir -Label 'InstallDirectory'

    $sourceNormalized = $SourceDir.TrimEnd('\')
    $destNormalized = $DestinationDir.TrimEnd('\')
    if ($destNormalized.StartsWith($sourceNormalized + '\', [StringComparison]::OrdinalIgnoreCase)) {
        throw "InstallDirectory '$DestinationDir' cannot be nested inside SourceDirectory '$SourceDir'."
    }

    $items = @(Get-ChildItem -LiteralPath $SourceDir -Force -ErrorAction Stop)
    foreach ($item in $items) {
        if ($item.Name -ieq 'appsettings.Local.json' -or $item.Name -like '*.tmp') {
            continue
        }
        $destPath = Join-Path $DestinationDir $item.Name
        if ($item.PSIsContainer) {
            Copy-Item -LiteralPath $item.FullName -Destination $destPath -Recurse -Force -ErrorAction Stop
        } else {
            Copy-Item -LiteralPath $item.FullName -Destination $destPath -Force -ErrorAction Stop
        }
    }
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

# Resolve source binary and source application directory.
$resolvedSourceBinary = ''
$resolvedSourceDir = ''
$executableName = 'LockService.exe'

if (-not [string]::IsNullOrWhiteSpace($BinaryPath)) {
    $resolvedSourceBinary = Assert-AbsolutePath -Path $BinaryPath -Name 'BinaryPath'
    if (-not (Test-Path -LiteralPath $resolvedSourceBinary -PathType Leaf)) {
        throw "Service binary not found: $resolvedSourceBinary"
    }
    if ([IO.Path]::GetExtension($resolvedSourceBinary) -ine '.exe') {
        throw "Service binary must be an executable (.exe): $resolvedSourceBinary"
    }
    $executableName = Split-Path -Path $resolvedSourceBinary -Leaf
    if (-not [string]::IsNullOrWhiteSpace($SourceDirectory)) {
        $resolvedSourceDir = Assert-AbsolutePath -Path $SourceDirectory -Name 'SourceDirectory'
        if (-not (Test-Path -LiteralPath $resolvedSourceDir -PathType Container)) {
            throw "SourceDirectory not found: $resolvedSourceDir"
        }
    } else {
        $resolvedSourceDir = Split-Path -Path $resolvedSourceBinary -Parent
    }
} elseif (-not [string]::IsNullOrWhiteSpace($SourceDirectory)) {
    $resolvedSourceDir = Assert-AbsolutePath -Path $SourceDirectory -Name 'SourceDirectory'
    if (-not (Test-Path -LiteralPath $resolvedSourceDir -PathType Container)) {
        throw "SourceDirectory not found: $resolvedSourceDir"
    }
    $resolvedSourceBinary = Join-Path $resolvedSourceDir $executableName
    if (-not (Test-Path -LiteralPath $resolvedSourceBinary -PathType Leaf)) {
        throw "Service binary '$executableName' not found in SourceDirectory: $resolvedSourceDir"
    }
} else {
    $repoRoot = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
    $candidates = @(
        (Join-Path $repoRoot 'LockService\bin\Release\net9.0-windows\win-x64\publish\LockService.exe'),
        (Join-Path $repoRoot 'LockService\bin\Release\net9.0-windows\publish\LockService.exe'),
        (Join-Path $repoRoot 'LockService\bin\Release\net9.0-windows\LockService.exe')
    )
    foreach ($candidate in $candidates) {
        if (Test-Path -LiteralPath $candidate -PathType Leaf) {
            $resolvedSourceBinary = [IO.Path]::GetFullPath($candidate)
            $resolvedSourceDir = Split-Path -Path $resolvedSourceBinary -Parent
            $executableName = Split-Path -Path $resolvedSourceBinary -Leaf
            break
        }
    }
    if ([string]::IsNullOrWhiteSpace($resolvedSourceBinary)) {
        throw "LockService.exe was not found in default Release/publish locations. Build or publish LockService first, or pass -SourceDirectory / -BinaryPath."
    }
}

if ($InPlace) {
    $resolvedInstallDir = $resolvedSourceDir
    $installedBinaryPath = $resolvedSourceBinary
    # Fail fast before making any modifications if -InPlace is not strictly admin-controlled.
    Assert-ServiceInstallSecurity -InstallDirectory $resolvedInstallDir -BinaryPath $installedBinaryPath
} else {
    $resolvedInstallDir = Assert-AbsolutePath -Path $InstallDirectory -Name 'InstallDirectory'
    $installRoot = [IO.Path]::GetPathRoot($resolvedInstallDir)
    if ($resolvedInstallDir.TrimEnd('\') -eq $installRoot.TrimEnd('\')) {
        throw "Refusing to install directly into drive root '$resolvedInstallDir'."
    }
    $installedBinaryPath = Join-Path $resolvedInstallDir $executableName
}

$isSameDirectory = ($resolvedSourceDir.TrimEnd('\') -ieq $resolvedInstallDir.TrimEnd('\'))
$resolvedStateDirectory = Assert-AbsolutePath -Path $StateDirectory -Name 'StateDirectory'
$resolvedSecretDirectory = Assert-AbsolutePath -Path $SecretDirectory -Name 'SecretDirectory'
$localConfigPath = Join-Path $resolvedInstallDir 'appsettings.Local.json'
$serviceSecretPath = Join-Path $resolvedSecretDirectory 'service.secret.dpapi'

Write-Host "Installing FocusLock Windows Service '$ServiceName'"
Write-Host "  SourceDirectory:  $resolvedSourceDir"
Write-Host "  InstallDirectory: $resolvedInstallDir$(if ($InPlace) { ' (InPlace)' } else { '' })"
Write-Host "  ServiceBinary:    $installedBinaryPath"
Write-Host "  StateDirectory:   $resolvedStateDirectory"
Write-Host "  SecretDirectory:  $resolvedSecretDirectory"
Write-Host "  NamedPipe:        $EnableNamedPipe"
Write-Host "  GraceSeconds:     $GracePeriodSeconds"
Write-Host "  Enforcement:      $([bool]$EnableEnforcement) (DryRun: $DryRun)"

# Stop existing service BEFORE staging files into InstallDirectory so locked binaries can be replaced cleanly.
$existingService = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if ($null -ne $existingService -and $existingService.Status -ne 'Stopped') {
    if ($PSCmdlet.ShouldProcess($ServiceName, 'Stop existing FocusLock service before updating binaries')) {
        Write-Host "Stopping existing service '$ServiceName' before updating..."
        Stop-Service -Name $ServiceName -ErrorAction Stop
        $existingService.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(30))
    }
}

if (-not $InPlace) {
    if (-not $isSameDirectory) {
        if ($PSCmdlet.ShouldProcess($resolvedInstallDir, "Copy published FocusLock files from '$resolvedSourceDir' and apply strict admin-only write ACLs")) {
            Copy-PublishedApplicationFiles -SourceDir $resolvedSourceDir -DestinationDir $resolvedInstallDir
            if (-not (Test-Path -LiteralPath $installedBinaryPath -PathType Leaf)) {
                throw "Expected installed service binary not found after copy: $installedBinaryPath"
            }
            Set-ServiceInstallDirectoryAcl -DirectoryPath $resolvedInstallDir
            Write-Host "Copied published application files and hardened ACLs on: $resolvedInstallDir"
        }
    } else {
        if ($PSCmdlet.ShouldProcess($resolvedInstallDir, 'Apply strict admin-only write ACLs to InstallDirectory')) {
            Set-ServiceInstallDirectoryAcl -DirectoryPath $resolvedInstallDir
            Write-Host "Hardened ACLs on: $resolvedInstallDir"
        }
    }
}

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

if ($PSCmdlet.ShouldProcess($localConfigPath, 'Write service appsettings.Local.json with strict ACL')) {
    $json = $localConfig | ConvertTo-Json -Depth 6
    $tempConfigPath = "$localConfigPath.tmp"
    $utf8NoBom = New-Object Text.UTF8Encoding $false
    try {
        [IO.File]::WriteAllText($tempConfigPath, $json + "`r`n", $utf8NoBom)
        Move-Item -LiteralPath $tempConfigPath -Destination $localConfigPath -Force
        Set-RestrictedFileAcl -FilePath $localConfigPath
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

# Verify ownership and non-admin non-writability on InstallDirectory, binaries, and appsettings.Local.json
# BEFORE registering or updating the LocalSystem Windows Service.
if ($PSCmdlet.ShouldProcess($ServiceName, 'Verify install directory security and register/update FocusLock Windows Service')) {
    Assert-ServiceInstallSecurity `
        -InstallDirectory $resolvedInstallDir `
        -BinaryPath $installedBinaryPath `
        -ConfigPath $localConfigPath

    if ($null -ne $existingService) {
        Invoke-ScCommand -Arguments "config $ServiceName binPath= `"\`"$installedBinaryPath\`"`" start= auto obj= LocalSystem" -Operation 'config'
    } else {
        Invoke-ScCommand -Arguments "create $ServiceName binPath= `"\`"$installedBinaryPath\`"`" start= auto obj= LocalSystem DisplayName= `"FocusLock`"" -Operation 'create'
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

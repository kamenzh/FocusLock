#Requires -Version 5.1
#Requires -RunAsAdministrator
[CmdletBinding(SupportsShouldProcess = $true)]
param(
    [string]$SourceDirectory = '',
    [string]$InstallDirectory = (Join-Path $env:ProgramFiles 'FocusLock\Companion'),
    [ValidateRange(1, 65535)][int]$Port = 42831,
    [ValidateSet('Dark', 'Light')][string]$Theme = 'Dark',
    [string]$TargetUsername = '',
    [switch]$SkipStartupShortcut,
    [bool]$StartMinimized = $true,
    [bool]$LowTimeWarningsEnabled = $true
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if (-not [Environment]::Is64BitProcess) {
    throw 'Run Install-FocusLockCompanion.ps1 from 64-bit Windows PowerShell.'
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
    try {
        $attrs = [IO.File]::GetAttributes($Path)
    } catch [IO.FileNotFoundException], [IO.DirectoryNotFoundException] {
        return
    }
    if (($attrs -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
        throw "Refusing to use reparse point / symbolic link for ${Label}: $Path"
    }
}

function Assert-NoReparsePointsInPathChain {
    param(
        [Parameter(Mandatory)][string]$RootPath,
        [Parameter(Mandatory)][string]$LeafPath,
        [Parameter(Mandatory)][string]$Label
    )

    $normalizedRoot = $RootPath.TrimEnd('\')
    $normalizedLeaf = $LeafPath.TrimEnd('\')
    Assert-NotReparsePoint -Path $normalizedRoot -Label $Label

    if ($normalizedLeaf.Equals($normalizedRoot, [StringComparison]::OrdinalIgnoreCase)) {
        return
    }

    if (-not $normalizedLeaf.StartsWith($normalizedRoot + '\', [StringComparison]::OrdinalIgnoreCase)) {
        throw "Path '$LeafPath' is not contained within root '$RootPath' for ${Label}."
    }

    $relative = $normalizedLeaf.Substring($normalizedRoot.Length + 1)
    $current = $normalizedRoot
    foreach ($segment in ($relative -split '[\\/]+')) {
        if ([string]::IsNullOrWhiteSpace($segment)) { continue }
        $current = Join-Path $current $segment
        Assert-NotReparsePoint -Path $current -Label $Label
    }
}

function Set-CompanionInstallDirectoryAcl {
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

function Copy-PublishedCompanionFiles {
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
        Assert-NotReparsePoint -Path $destPath -Label 'InstalledItem'
        if ($item.PSIsContainer) {
            if (Test-Path -LiteralPath $destPath -PathType Container) {
                foreach ($existingChild in @(Get-ChildItem -LiteralPath $destPath -Recurse -Force -ErrorAction Stop)) {
                    Assert-NotReparsePoint -Path $existingChild.FullName -Label 'InstalledItem'
                }
            }
            Copy-Item -LiteralPath $item.FullName -Destination $DestinationDir -Recurse -Force -ErrorAction Stop
        } else {
            Copy-Item -LiteralPath $item.FullName -Destination $destPath -Force -ErrorAction Stop
        }
    }
}

function Resolve-StartupFolderInfo {
    param([string]$Username)

    if ([string]::IsNullOrWhiteSpace($Username)) {
        $allUsersStartup = Assert-AbsolutePath -Path (Join-Path $env:ProgramData 'Microsoft\Windows\Start Menu\Programs\Startup') -Name 'AllUsersStartupDirectory'
        return [PSCustomObject]@{
            RootPath    = ''
            StartupPath = $allUsersStartup
        }
    }

    $account = New-Object Security.Principal.NTAccount($env:COMPUTERNAME, $Username)
    try {
        $sid = $account.Translate([Security.Principal.SecurityIdentifier]).Value
    } catch {
        throw "Could not resolve local user account '$Username': $($_.Exception.Message)"
    }

    $profileRegPath = "Registry::HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\$sid"
    if (-not (Test-Path -LiteralPath $profileRegPath)) {
        throw "User profile for '$Username' (SID $sid) was not found. Have the user sign in at least once, or omit -TargetUsername to install the All-Users startup shortcut."
    }

    $profileProps = Get-ItemProperty -LiteralPath $profileRegPath -Name 'ProfileImagePath' -ErrorAction Stop
    $profileRoot = Assert-AbsolutePath -Path ([string]$profileProps.ProfileImagePath) -Name 'UserProfileDirectory'
    $startupDir = Assert-AbsolutePath -Path (Join-Path $profileRoot 'AppData\Roaming\Microsoft\Windows\Start Menu\Programs\Startup') -Name 'UserStartupDirectory'
    Assert-NoReparsePointsInPathChain -RootPath $profileRoot -LeafPath $startupDir -Label 'UserStartupDirectory'

    return [PSCustomObject]@{
        RootPath    = $profileRoot
        StartupPath = $startupDir
    }
}

function New-CompanionStartupShortcut {
    param(
        [Parameter(Mandatory)][string]$ShortcutPath,
        [Parameter(Mandatory)][string]$TargetExePath,
        [Parameter(Mandatory)][string]$WorkingDirectory,
        [bool]$LaunchMinimized,
        [string]$AncestorRootPath = ''
    )

    $startupDir = Split-Path -Path $ShortcutPath -Parent
    if (-not [string]::IsNullOrWhiteSpace($AncestorRootPath)) {
        Assert-NoReparsePointsInPathChain -RootPath $AncestorRootPath -LeafPath $startupDir -Label 'StartupDirectory'
    } else {
        Assert-NotReparsePoint -Path $startupDir -Label 'StartupDirectory'
    }

    [IO.Directory]::CreateDirectory($startupDir) | Out-Null

    if (-not [string]::IsNullOrWhiteSpace($AncestorRootPath)) {
        Assert-NoReparsePointsInPathChain -RootPath $AncestorRootPath -LeafPath $startupDir -Label 'StartupDirectory'
    } else {
        Assert-NotReparsePoint -Path $startupDir -Label 'StartupDirectory'
    }
    Assert-NotReparsePoint -Path $ShortcutPath -Label 'StartupShortcut'

    $shell = New-Object -ComObject WScript.Shell
    try {
        $shortcut = $shell.CreateShortcut($ShortcutPath)
        $shortcut.TargetPath = $TargetExePath
        $shortcut.WorkingDirectory = $WorkingDirectory
        $shortcut.Arguments = if ($LaunchMinimized) { '--minimized' } else { '' }
        $shortcut.Description = 'FocusLock Companion — Personal screen-time & self-lock dashboard'
        $shortcut.IconLocation = "$TargetExePath,0"
        $shortcut.Save()
    } finally {
        if ($null -ne $shell) {
            [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($shell)
        }
    }
}

Assert-ValidLocalUsername -Username $TargetUsername -Name 'TargetUsername'

$executableName = 'FocusLock.Companion.exe'
$resolvedSourceDir = ''
$resolvedSourceBinary = ''

if (-not [string]::IsNullOrWhiteSpace($SourceDirectory)) {
    $resolvedSourceDir = Assert-AbsolutePath -Path $SourceDirectory -Name 'SourceDirectory'
    if (-not (Test-Path -LiteralPath $resolvedSourceDir -PathType Container)) {
        throw "SourceDirectory not found: $resolvedSourceDir"
    }
    $resolvedSourceBinary = Join-Path $resolvedSourceDir $executableName
    if (-not (Test-Path -LiteralPath $resolvedSourceBinary -PathType Leaf)) {
        throw "Companion binary '$executableName' not found in SourceDirectory: $resolvedSourceDir"
    }
} else {
    $repoRoot = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
    $candidates = @(
        (Join-Path $repoRoot 'FocusLock.Companion\bin\Release\net9.0-windows\win-x64\publish\FocusLock.Companion.exe'),
        (Join-Path $repoRoot 'FocusLock.Companion\bin\Release\net9.0-windows\publish\FocusLock.Companion.exe'),
        (Join-Path $repoRoot 'FocusLock.Companion\bin\Release\net9.0-windows\FocusLock.Companion.exe')
    )
    foreach ($candidate in $candidates) {
        if (Test-Path -LiteralPath $candidate -PathType Leaf) {
            $resolvedSourceBinary = [IO.Path]::GetFullPath($candidate)
            $resolvedSourceDir = Split-Path -Path $resolvedSourceBinary -Parent
            break
        }
    }
    if ([string]::IsNullOrWhiteSpace($resolvedSourceBinary)) {
        throw 'FocusLock.Companion.exe was not found in default Release/publish locations. Build or publish FocusLock.Companion first, or pass -SourceDirectory.'
    }
}

$resolvedInstallDir = Assert-AbsolutePath -Path $InstallDirectory -Name 'InstallDirectory'
$installRoot = [IO.Path]::GetPathRoot($resolvedInstallDir)
if ($resolvedInstallDir.TrimEnd('\') -eq $installRoot.TrimEnd('\')) {
    throw "Refusing to install directly into drive root '$resolvedInstallDir'."
}

$installedBinaryPath = Join-Path $resolvedInstallDir $executableName
$localConfigPath = Join-Path $resolvedInstallDir 'appsettings.Local.json'
$isSameDirectory = ($resolvedSourceDir.TrimEnd('\') -ieq $resolvedInstallDir.TrimEnd('\'))

Write-Host 'Installing FocusLock Companion'
Write-Host "  SourceDirectory:  $resolvedSourceDir"
Write-Host "  InstallDirectory: $resolvedInstallDir"
Write-Host "  CompanionBinary:  $installedBinaryPath"
Write-Host "  LoopbackPort:     $Port"
Write-Host "  DefaultTheme:     $Theme"
Write-Host "  StartupShortcut:  $(if ($SkipStartupShortcut) { 'Skipped' } elseif ([string]::IsNullOrWhiteSpace($TargetUsername)) { 'All Users' } else { "User '$TargetUsername'" })"

$runningProcs = @(Get-Process -Name 'FocusLock.Companion' -ErrorAction SilentlyContinue)
if ($runningProcs.Count -gt 0) {
    if ($PSCmdlet.ShouldProcess('FocusLock.Companion', 'Stop running FocusLock Companion instances before updating binaries')) {
        $runningProcs | Stop-Process -Force -ErrorAction Stop
        Start-Sleep -Milliseconds 400
    }
}

if (-not $isSameDirectory) {
    if ($PSCmdlet.ShouldProcess($resolvedInstallDir, "Copy FocusLock Companion files from '$resolvedSourceDir'")) {
        Copy-PublishedCompanionFiles -SourceDir $resolvedSourceDir -DestinationDir $resolvedInstallDir
        if (-not (Test-Path -LiteralPath $installedBinaryPath -PathType Leaf)) {
            throw "Expected installed binary not found after copy: $installedBinaryPath"
        }
    }
}

$localConfig = [ordered]@{
    Host                   = '127.0.0.1'
    Port                   = $Port
    PollIntervalSeconds    = 2
    Theme                  = $Theme
    MinimizeToTrayOnClose  = $true
    LowTimeWarningsEnabled = [bool]$LowTimeWarningsEnabled
}

if ($PSCmdlet.ShouldProcess($localConfigPath, 'Write FocusLock Companion appsettings.Local.json')) {
    Assert-NotReparsePoint -Path $resolvedInstallDir -Label 'InstallDirectory'
    [IO.Directory]::CreateDirectory($resolvedInstallDir) | Out-Null
    Assert-NotReparsePoint -Path $resolvedInstallDir -Label 'InstallDirectory'
    $json = $localConfig | ConvertTo-Json -Depth 4
    $tempConfigPath = "$localConfigPath.tmp"
    Assert-NotReparsePoint -Path $tempConfigPath -Label 'TempLocalConfig'
    Assert-NotReparsePoint -Path $localConfigPath -Label 'LocalConfig'
    $utf8NoBom = New-Object Text.UTF8Encoding $false
    try {
        [IO.File]::WriteAllText($tempConfigPath, $json + "`r`n", $utf8NoBom)
        Move-Item -LiteralPath $tempConfigPath -Destination $localConfigPath -Force
    } finally {
        if (Test-Path -LiteralPath $tempConfigPath) {
            Remove-Item -LiteralPath $tempConfigPath -Force
        }
    }
}

if ($PSCmdlet.ShouldProcess($resolvedInstallDir, 'Apply read-only ACL for Users (FullControl for SYSTEM and Administrators)')) {
    Set-CompanionInstallDirectoryAcl -DirectoryPath $resolvedInstallDir
    Write-Host "Hardened ACLs on: $resolvedInstallDir"
}

if (-not $SkipStartupShortcut) {
    $startupInfo = Resolve-StartupFolderInfo -Username $TargetUsername
    $shortcutPath = Join-Path $startupInfo.StartupPath 'FocusLock Companion.lnk'
    if ($PSCmdlet.ShouldProcess($shortcutPath, 'Create Windows Startup shortcut for FocusLock Companion')) {
        New-CompanionStartupShortcut `
            -ShortcutPath $shortcutPath `
            -TargetExePath $installedBinaryPath `
            -WorkingDirectory $resolvedInstallDir `
            -LaunchMinimized $StartMinimized `
            -AncestorRootPath $startupInfo.RootPath
        Write-Host "Created Startup shortcut: $shortcutPath"
    }
}

Write-Host 'FocusLock Companion installation complete.'

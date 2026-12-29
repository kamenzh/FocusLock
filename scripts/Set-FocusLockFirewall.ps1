#Requires -Version 5.1
#Requires -RunAsAdministrator
<#
.SYNOPSIS
    Manages the Windows Defender Firewall rule for FocusLock opt-in LAN HTTPS + mTLS.
.DESCRIPTION
    Strictly scopes inbound TCP access to the Windows 'Private' network profile and a
    local/private remote address scope (default: LocalSubnet). Explicitly refuses Public
    or Any firewall profiles.
#>
[CmdletBinding(SupportsShouldProcess = $true)]
param(
    [Parameter(Mandatory = $true)]
    [ValidateSet('Enable', 'Disable', 'Status')]
    [string]$Action,

    [ValidateRange(1, 65535)]
    [int]$Port = 42832,

    [ValidateRange(0, 65535)]
    [int]$FamilyPort = 0,

    [string]$RemoteAddress = 'LocalSubnet',

    [string]$Profile = 'Private'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$ruleId = 'FocusLock-LAN-HTTPS-Private'
$displayName = 'FocusLock LAN HTTPS (Private Only)'
$familyRuleId = 'FocusLock-LAN-Family-HTTPS-Private'
$familyDisplayName = 'FocusLock LAN Family HTTPS (Private Only)'

if ($Profile -ne 'Private') {
    throw "Refusing to configure FocusLock firewall rule for profile '$Profile'. Only the 'Private' profile is permitted (Public and Any profiles are explicitly forbidden)."
}

$trimmedRemote = if ($null -eq $RemoteAddress) { '' } else { $RemoteAddress.Trim() }
if ([string]::IsNullOrWhiteSpace($trimmedRemote)) {
    throw 'RemoteAddress cannot be empty. Use LocalSubnet or a specific private CIDR/IP address.'
}

$forbiddenRemotes = @('Any', '*', '0.0.0.0/0', '::/0', 'Internet')
foreach ($forbidden in $forbiddenRemotes) {
    if ($trimmedRemote.Equals($forbidden, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing overly broad RemoteAddress '$trimmedRemote'. Restrict LAN access to 'LocalSubnet' or explicit private LAN IP/CIDR ranges."
    }
}

if ($FamilyPort -gt 0 -and $Action -eq 'Enable' -and $FamilyPort -eq $Port) {
    throw "FamilyPort ($FamilyPort) must be different from Port ($Port)."
}

function Enable-FocusLockFirewallRule {
    [CmdletBinding(SupportsShouldProcess = $true)]
    param(
        [Parameter(Mandatory = $true)][string]$Name,
        [Parameter(Mandatory = $true)][string]$DisplayName,
        [Parameter(Mandatory = $true)][string]$Description,
        [Parameter(Mandatory = $true)][int]$LocalPort,
        [Parameter(Mandatory = $true)][string]$AllowedRemoteAddress
    )

    $existing = Get-NetFirewallRule -Name $Name -ErrorAction SilentlyContinue
    if ($existing) {
        if ($PSCmdlet.ShouldProcess($DisplayName, 'Replace existing Private LAN firewall rule')) {
            Remove-NetFirewallRule -Name $Name -ErrorAction Stop
        } else {
            return
        }
    }

    $targetDescription = "TCP port $LocalPort, Profile=Private, RemoteAddress=$AllowedRemoteAddress"
    if ($PSCmdlet.ShouldProcess($DisplayName, "Create inbound allow rule ($targetDescription)")) {
        New-NetFirewallRule `
            -Name $Name `
            -DisplayName $DisplayName `
            -Description $Description `
            -Direction Inbound `
            -Action Allow `
            -Protocol TCP `
            -LocalPort $LocalPort `
            -Profile Private `
            -RemoteAddress $AllowedRemoteAddress `
            -Enabled True | Out-Null

        Write-Host "Enabled firewall rule '$DisplayName' ($targetDescription)."
    }
}

function Disable-FocusLockFirewallRule {
    [CmdletBinding(SupportsShouldProcess = $true)]
    param(
        [Parameter(Mandatory = $true)][string]$Name,
        [Parameter(Mandatory = $true)][string]$DisplayName
    )

    $existing = Get-NetFirewallRule -Name $Name -ErrorAction SilentlyContinue
    if (-not $existing) {
        Write-Host "Firewall rule '$DisplayName' is already absent."
        return
    }

    if ($PSCmdlet.ShouldProcess($DisplayName, 'Remove FocusLock LAN firewall rule')) {
        Remove-NetFirewallRule -Name $Name -ErrorAction Stop
        Write-Host "Removed firewall rule '$DisplayName'."
    }
}

function Show-FocusLockFirewallRuleStatus {
    param(
        [Parameter(Mandatory = $true)][string]$Name,
        [Parameter(Mandatory = $true)][string]$DisplayName
    )

    $existing = Get-NetFirewallRule -Name $Name -ErrorAction SilentlyContinue
    if (-not $existing) {
        Write-Host "Status: DISABLED (no firewall rule '$DisplayName' found)."
        return
    }

    $portFilter = $existing | Get-NetFirewallPortFilter
    $addrFilter = $existing | Get-NetFirewallAddressFilter
    [PSCustomObject]@{
        Name          = $existing.Name
        DisplayName   = $existing.DisplayName
        Enabled       = $existing.Enabled
        Profile       = $existing.Profile
        Direction     = $existing.Direction
        Action        = $existing.Action
        Protocol      = $portFilter.Protocol
        LocalPort     = $portFilter.LocalPort
        RemoteAddress = ($addrFilter.RemoteAddress -join ', ')
    } | Format-List
}

switch ($Action) {
    'Enable' {
        Enable-FocusLockFirewallRule `
            -Name $ruleId `
            -DisplayName $displayName `
            -Description 'Allows FocusLock LAN HTTPS + mTLS traffic strictly on Private networks.' `
            -LocalPort $Port `
            -AllowedRemoteAddress $trimmedRemote

        if ($FamilyPort -gt 0) {
            Enable-FocusLockFirewallRule `
                -Name $familyRuleId `
                -DisplayName $familyDisplayName `
                -Description 'Allows FocusLock LAN Family HTTPS portal traffic strictly on Private networks.' `
                -LocalPort $FamilyPort `
                -AllowedRemoteAddress $trimmedRemote
        }
    }

    'Disable' {
        Disable-FocusLockFirewallRule -Name $ruleId -DisplayName $displayName

        if ($FamilyPort -gt 0) {
            Disable-FocusLockFirewallRule -Name $familyRuleId -DisplayName $familyDisplayName
        }
    }

    'Status' {
        Show-FocusLockFirewallRuleStatus -Name $ruleId -DisplayName $displayName

        if ($FamilyPort -gt 0) {
            Show-FocusLockFirewallRuleStatus -Name $familyRuleId -DisplayName $familyDisplayName
        }
    }
}

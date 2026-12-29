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

    [string]$RemoteAddress = 'LocalSubnet',

    [string]$Profile = 'Private'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$ruleId = 'FocusLock-LAN-HTTPS-Private'
$displayName = 'FocusLock LAN HTTPS (Private Only)'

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

switch ($Action) {
    'Enable' {
        $existing = Get-NetFirewallRule -Name $ruleId -ErrorAction SilentlyContinue
        if ($existing) {
            if ($PSCmdlet.ShouldProcess($displayName, 'Replace existing Private LAN firewall rule')) {
                Remove-NetFirewallRule -Name $ruleId -ErrorAction Stop
            } else {
                return
            }
        }

        $targetDescription = "TCP port $Port, Profile=Private, RemoteAddress=$trimmedRemote"
        if ($PSCmdlet.ShouldProcess($displayName, "Create inbound allow rule ($targetDescription)")) {
            New-NetFirewallRule `
                -Name $ruleId `
                -DisplayName $displayName `
                -Description 'Allows FocusLock LAN HTTPS + mTLS traffic strictly on Private networks.' `
                -Direction Inbound `
                -Action Allow `
                -Protocol TCP `
                -LocalPort $Port `
                -Profile Private `
                -RemoteAddress $trimmedRemote `
                -Enabled True | Out-Null

            Write-Host "Enabled firewall rule '$displayName' ($targetDescription)."
        }
    }

    'Disable' {
        $existing = Get-NetFirewallRule -Name $ruleId -ErrorAction SilentlyContinue
        if (-not $existing) {
            Write-Host "Firewall rule '$displayName' is already absent."
            return
        }

        if ($PSCmdlet.ShouldProcess($displayName, 'Remove FocusLock LAN firewall rule')) {
            Remove-NetFirewallRule -Name $ruleId -ErrorAction Stop
            Write-Host "Removed firewall rule '$displayName'."
        }
    }

    'Status' {
        $existing = Get-NetFirewallRule -Name $ruleId -ErrorAction SilentlyContinue
        if (-not $existing) {
            Write-Host "Status: DISABLED (no firewall rule '$displayName' found)."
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
}

#Requires -Version 5.1
[CmdletBinding()]
param(
    [Parameter(Mandatory, ValueFromPipeline)][string]$Base64Secret,
    [ValidateSet('Service', 'Controller', 'Both')][string]$For = 'Both',
    [string]$SecretDirectory = (Join-Path $env:LOCALAPPDATA 'FocusLock\Secrets'),
    [ValidateSet('CurrentUser', 'LocalMachine')][string]$Scope = 'CurrentUser'
)
process {
    Set-StrictMode -Version Latest
    $ErrorActionPreference = 'Stop'
    Add-Type -AssemblyName System.Security
    $key = $null
    $trimmed = $null
    try {
        $trimmed = if ($null -ne $Base64Secret) { $Base64Secret.Trim() } else { '' }
        if ([string]::IsNullOrEmpty($trimmed)) { throw 'Input must be a base64-encoded 32-byte secret.' }
        try { $key = [Convert]::FromBase64String($trimmed) }
        catch { throw 'Input must be a base64-encoded 32-byte secret.' }
        if ($key.Length -ne 32) { throw 'FocusLock requires exactly 32 cryptographically random bytes.' }

        $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
        $principal = New-Object Security.Principal.WindowsPrincipal $identity
        $isAdmin = $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
        if ($Scope -eq 'LocalMachine' -and -not $isAdmin) {
            throw 'LocalMachine DPAPI scope requires an elevated administrator PowerShell session.'
        }

        $directory = [IO.Path]::GetFullPath([Environment]::ExpandEnvironmentVariables($SecretDirectory))
        [IO.Directory]::CreateDirectory($directory) | Out-Null

        # Restrict this dedicated secret directory using Get-Acl so existing valid ownership is preserved.
        $owner = $identity.User
        $systemSid = New-Object Security.Principal.SecurityIdentifier 'S-1-5-18'
        $adminSid = New-Object Security.Principal.SecurityIdentifier 'S-1-5-32-544'
        $acl = Get-Acl -LiteralPath $directory
        $currentOwnerSid = $null
        try { $currentOwnerSid = $acl.GetOwner([Security.Principal.SecurityIdentifier]) } catch { }
        if ($Scope -eq 'LocalMachine') {
            if ($currentOwnerSid -ne $adminSid -and $currentOwnerSid -ne $systemSid) {
                $acl.SetOwner($adminSid)
            }
        } elseif ($null -eq $currentOwnerSid -or ($currentOwnerSid -ne $owner -and $currentOwnerSid -ne $adminSid -and $currentOwnerSid -ne $systemSid)) {
            $acl.SetOwner($owner)
        }
        $acl.SetAccessRuleProtection($true, $false)
        foreach ($existing in @($acl.GetAccessRules($true, $false, [Security.Principal.SecurityIdentifier]))) {
            [void]$acl.RemoveAccessRuleSpecific($existing)
        }
        $allowedSids = if ($Scope -eq 'LocalMachine') { @($systemSid, $adminSid) } else { @($owner, $systemSid, $adminSid) }
        $seen = @{}
        foreach ($sid in $allowedSids) {
            if ($seen.ContainsKey($sid.Value)) { continue }
            $seen[$sid.Value] = $true
            $rule = New-Object Security.AccessControl.FileSystemAccessRule($sid, 'FullControl', 'ContainerInherit,ObjectInherit', 'None', 'Allow')
            $acl.AddAccessRule($rule)
        }
        Set-Acl -LiteralPath $directory -AclObject $acl

        $entropy = [Text.Encoding]::UTF8.GetBytes('FocusLock.SharedSecret.v1')
        $dpapiScope = [Security.Cryptography.DataProtectionScope]$Scope
        $protected = [Security.Cryptography.ProtectedData]::Protect($key, $entropy, $dpapiScope)
        $roles = if ($For -eq 'Both') { @('Service','Controller') } else { @($For) }
        foreach ($role in $roles) {
            $destination = Join-Path $directory ($role.ToLowerInvariant() + '.secret.dpapi')
            $temporary = $destination + '.tmp'
            try {
                [IO.File]::WriteAllBytes($temporary, $protected)
                Move-Item -LiteralPath $temporary -Destination $destination -Force
                Write-Host "Stored DPAPI $Scope copy: $destination"
            } finally { if (Test-Path -LiteralPath $temporary) { Remove-Item -LiteralPath $temporary } }
        }
    } finally {
        if ($key) { [Array]::Clear($key, 0, $key.Length) }
        $trimmed = $null
        $Base64Secret = $null
    }
}

# FocusLock Deployment & Operations Guide

This guide covers end-to-end setup for **Local Development**, **Production Windows Service Installation & Uninstallation**, **Secure LAN HTTPS + mTLS & Firewall**, **Mobile Web PWA Pairing**, **Multi-PC Controller Configuration**, and **Offline Emergency Recovery**.

---

## Prerequisites & Account Hygiene

- **OS**: Windows 10 or Windows 11 (64-bit). Domain Controllers are explicitly unsupported.
- **Runtime**: [.NET 9 SDK](https://dotnet.microsoft.com/download/dotnet/9.0) (for building/development) or .NET 9 ASP.NET Core + Desktop Runtime (for published binaries).
- **Shell**: 64-bit Windows PowerShell 5.1+ (scripts that manage services, ACLs, firewall rules, or recovery enforce `#Requires -RunAsAdministrator` and 64-bit execution).
- **Account Separation**:
  - Always operate FocusLock from a **separate local administrator account**.
  - Target **only** a **Standard (non-administrator) local Windows account**.
  - Start with a disposable test account (`FocusLockTest`) before targeting a real family account.

### Creating a Disposable Standard Test Account

Run from an **elevated 64-bit PowerShell**:

```powershell
$password = Read-Host 'Password for disposable FocusLockTest' -AsSecureString
New-LocalUser -Name 'FocusLockTest' -Password $password -Description 'Disposable FocusLock test account'
Add-LocalGroupMember -SID 'S-1-5-32-545' -Member "$env:COMPUTERNAME\FocusLockTest"
Get-LocalUser -Name FocusLockTest | Select-Object Name, Enabled, SID
```

> [!WARNING]
> **Never** add the target account to `Administrators`, `Backup Operators`, `Account Operators`, or `Server Operators`. FocusLock will refuse to target privileged accounts.

---

## 1. Local Development Setup

### Step 1: Build and Verify Tests

```powershell
dotnet restore FocusLock.sln
dotnet build FocusLock.sln
dotnet test FocusLock.sln
```

Expected result: **351 passed** (286 `LockService.Tests` + 65 `LockController.Tests`), 0 failed, 0 skipped.

### Step 2: Provision Local Shared Secrets (DPAPI `CurrentUser`)

Run under the local administrator Windows identity that will run `LockService` and `LockController`:

```powershell
.\scripts\Generate-SharedSecret.ps1 | .\scripts\Set-SharedSecret.ps1 -For Both
```

`Set-SharedSecret.ps1` parameters:

| Parameter | Default | Description |
| :--- | :--- | :--- |
| `-Base64Secret` | *(pipeline, mandatory)* | Base64 string decoding to exactly 32 random bytes. |
| `-For` | `Both` | `Service`, `Controller`, or `Both` (`service.secret.dpapi` / `controller.secret.dpapi`). |
| `-SecretDirectory` | `%LOCALAPPDATA%\FocusLock\Secrets` | Dedicated directory; script strips inheritance and locks ACL to owner, `SYSTEM`, and `Administrators` (or `SYSTEM` + `Administrators` for `LocalMachine`). |
| `-Scope` | `CurrentUser` | DPAPI scope: `CurrentUser` or `LocalMachine` (requires elevation). |

> [!IMPORTANT]
> **Do not** pass plaintext secrets as command-line arguments, commit `.dpapi` files, or store keys in `appsettings.json`. Both `*.dpapi` and `appsettings.Local.json` are gitignored.

### Step 3: Configure Local Overrides (Optional)

`LockService` loads configuration in order:
1. `appsettings.json`
2. `appsettings.{Environment}.json`
3. `appsettings.Local.json` *(optional, gitignored — see [`LockService/appsettings.Local.example.json`](../LockService/appsettings.Local.example.json))*
4. Environment variables (double underscore syntax, e.g. `Service__StateDirectory`, `AccountEnforcement__Enabled`, `Authentication__SecretFile`, `Authentication__Scope`)
5. Command-line arguments

### Step 4: Run in Timer-Only Mode (Zero Account Changes)

```powershell
dotnet run --project LockService --launch-profile LockService -- `
    --Service:StateDirectory="$env:LOCALAPPDATA\FocusLock-Dev" `
    --AccountEnforcement:Enabled=false `
    --AccountEnforcement:DryRun=true
```

In a second terminal under the same Windows user:

```powershell
dotnet run --project LockController
```

Verify:
1. Health endpoint: `Invoke-RestMethod http://127.0.0.1:42831/api/health` → `@{ status = "ok" }`.
2. Replay protection check (read-only, no account changes):
   ```powershell
   .\scripts\Test-ReplayProtection.ps1
   ```
   Optional parameters: `-SecretFile <path>` and `-Port <int>` (default `42831`).
3. Audit log inspection:
   ```powershell
   Get-Content "$env:LOCALAPPDATA\FocusLock-Dev\audit\security-audit.jsonl" -Tail 10
   ```

### Step 5: Test DryRun and Real Enforcement (Disposable Account)

Start from an **elevated** terminal under the same identity that provisioned the secret:

```powershell
# DryRun first (validates target & logs intended actions without modifying account)
dotnet run --project LockService --launch-profile LockService -- `
    --Service:StateDirectory="$env:LOCALAPPDATA\FocusLock-Enforcement" `
    --AccountEnforcement:Enabled=true `
    --AccountEnforcement:TargetUsername="FocusLockTest" `
    --AccountEnforcement:RecoveryAdminUsername="YourAdminUsername" `
    --AccountEnforcement:DryRun=true

# Real enforcement (disables FocusLockTest and logs off its interactive sessions)
dotnet run --project LockService --launch-profile LockService -- `
    --Service:StateDirectory="$env:LOCALAPPDATA\FocusLock-Enforcement" `
    --AccountEnforcement:Enabled=true `
    --AccountEnforcement:TargetUsername="FocusLockTest" `
    --AccountEnforcement:RecoveryAdminUsername="YourAdminUsername" `
    --AccountEnforcement:DryRun=false `
    --Service:GracePeriodSeconds=30
```

> [!WARNING]
> Prefer setting `AccountEnforcement:TargetUsername` and `RecoveryAdminUsername` in `appsettings.Local.json` (or machine environment variables) rather than CLI arguments so `Recover-TargetAccount.ps1` automatically reads the exact same configuration.

---

## 2. Production Windows Service Installation & Uninstallation

Running `LockService` as an automatic `LocalSystem` Windows Service ensures enforcement, expiration, daily usage tracking, and scheduled windows persist cleanly across logoffs and reboots.

### Step 1: Publish `LockService`

```powershell
dotnet publish LockService/LockService.csproj -c Release -r win-x64 --self-contained false
```

*(Alternatively pass `--self-contained true` to bundle the .NET 9 runtime. `Install-FocusLockService.ps1` automatically searches `LockService\bin\Release\net9.0-windows\win-x64\publish\LockService.exe`, `...\publish\LockService.exe`, and `...\LockService.exe`, or accepts an explicit `-BinaryPath`.)*

### Step 2: Install the Service (`Install-FocusLockService.ps1`)

Run from an **elevated 64-bit PowerShell** (you can preview with `-WhatIf` first):

```powershell
# Recommended: install in DryRun first to verify startup diagnostics and Controller connectivity
.\scripts\Install-FocusLockService.ps1 `
    -TargetUsername "FocusLockTest" `
    -RecoveryAdminUsername "YourAdminUsername" `
    -EnableEnforcement `
    -DryRun:$true `
    -GracePeriodSeconds 60 `
    -EnableNamedPipe:$true `
    -GenerateSecret
```

Once verified, switch to real enforcement by re-running with `-DryRun:$false` (omit `-GenerateSecret` to keep the existing key):

```powershell
.\scripts\Install-FocusLockService.ps1 `
    -TargetUsername "FocusLockTest" `
    -RecoveryAdminUsername "YourAdminUsername" `
    -EnableEnforcement `
    -DryRun:$false `
    -GracePeriodSeconds 60 `
    -EnableNamedPipe:$true
```

#### `Install-FocusLockService.ps1` Parameters

| Parameter | Default | Description |
| :--- | :--- | :--- |
| `-BinaryPath` | Auto-detected Release/publish `LockService.exe` | Absolute path to `LockService.exe`. |
| `-ServiceName` | `FocusLock` | Windows Service name (1–64 chars: `A-Za-z0-9_-`). |
| `-StateDirectory` | `%ProgramData%\FocusLock` | Absolute path for `state.json`, `policies.json`, `nonce-cache.json`, `service.lock`, and `audit\`. Locked to `SYSTEM` + `Administrators`. |
| `-SecretDirectory` | `%ProgramData%\FocusLock\Secrets` | Absolute path for `service.secret.dpapi`. Locked to `SYSTEM` + `Administrators`. |
| `-TargetUsername` | `""` | Unqualified local Standard username (required when `-EnableEnforcement` is set). |
| `-RecoveryAdminUsername` | `""` | Separate local administrator username (cannot equal `-TargetUsername`). |
| `-EnableEnforcement` | `$false` | Enables `AccountEnforcement:Enabled`. |
| `-DryRun` | `$true` | Simulates enforcement when `$true`; performs real SAM/WTS actions when `$false`. |
| `-GracePeriodSeconds` | `60` | Pre-logoff `WTSSendMessage` warning countdown (0–600 seconds; 0 disables grace delay). |
| `-EnableNamedPipe` | `$true` | Enables admin-only Named Pipe IPC (`\\.\pipe\FocusLockControl`). |
| `-GenerateSecret` | `$false` | Generates a fresh 32-byte key and provisions both the `LocalMachine` service copy (`<SecretDirectory>\service.secret.dpapi`) and the current admin's `CurrentUser` controller copy (`%LOCALAPPDATA%\FocusLock\Secrets\controller.secret.dpapi`). |

#### What the Installer Configures Automatically

1. Creates `StateDirectory` and `SecretDirectory` with inheritance disabled and NTFS `FullControl` granted **only** to `SYSTEM` and `BUILTIN\Administrators`.
2. Atomically writes `appsettings.Local.json` alongside `LockService.exe` with `Authentication:Scope = "LocalMachine"`.
3. Registers (or updates) the Windows Service under `LocalSystem` with `start= auto`.
4. Configures Windows SCM crash recovery: restarts after **5s**, **15s**, and **60s** (`reset= 86400`, `failureflag 1`).
5. Starts the service and verifies `http://127.0.0.1:42831/api/health` returns `{"status":"ok"}`.
6. When running as a Windows Service, `LockService` writes structured startup diagnostics and operational logs to the **Windows Event Log** (`Application` log, source `FocusLock`):

```powershell
Get-EventLog -LogName Application -Source FocusLock -Newest 15 | Format-Table TimeGenerated, EntryType, Message -Wrap
```

### Step 3: Rotating the Shared Secret in Production

To rotate the key without discarding active lock state or nonces:

```powershell
# Run from an elevated 64-bit PowerShell under your admin account
$newKey = .\scripts\Generate-SharedSecret.ps1
$newKey | .\scripts\Set-SharedSecret.ps1 -For Service -SecretDirectory "$env:ProgramData\FocusLock\Secrets" -Scope LocalMachine
$newKey | .\scripts\Set-SharedSecret.ps1 -For Controller -SecretDirectory "$env:LOCALAPPDATA\FocusLock\Secrets" -Scope CurrentUser
Remove-Variable newKey
```

`CachingSecretStore` watches the secret file timestamp and automatically invalidates its cache on mismatch, so rotation works seamlessly.

### Step 4: Safe Service Uninstallation (`Uninstall-FocusLockService.ps1`)

Run from an **elevated 64-bit PowerShell**:

```powershell
# Recommended: automatically re-enables the target account if a FocusLock-owned lock is active
.\scripts\Uninstall-FocusLockService.ps1 -RecoverTarget
```

`Uninstall-FocusLockService.ps1` resolves the installed service's actual `StateDirectory` from its merged configuration, **stops the service first**, acquires the exclusive `service.lock` lease, and inspects `<StateDirectory>\state.json` under the lease. If `accountDisabledByFocusLock` or `disablePending` is `true` (or if `state.json` is corrupt), it releases the lease, restarts the service if it was running, and **refuses** to uninstall unless you pass:
- `-RecoverTarget`: Automatically invokes `scripts/Recover-TargetAccount.ps1` (passing `-ServiceName`, resolved config path, and state directory) first and verifies the state file was archived before deleting the service.
- `-Force`: Overrides the safeguard with a warning (only use if you intend to manually restore the account).

Additional parameters: `-ServiceName` (default `FocusLock`), `-StateDirectory` (default `%ProgramData%\FocusLock`), `-ConfigurationPath` (explicit config override for recovery), and `-RemoveState` (deletes `StateDirectory` and audit logs; preserved by default).

---

## 3. Secure LAN HTTPS + mTLS & Windows Firewall Setup

LAN mode is **disabled by default** (`Lan:Enabled = false`). FocusLock never allows plaintext HTTP on a LAN interface — remote access requires HTTPS (TLS 1.2/1.3), mutual TLS client certificates, and a strictly scoped Private-network firewall rule.

### Step 1: Generate the Private FocusLock PKI

Run from an **elevated 64-bit PowerShell**:

```powershell
.\scripts\New-FocusLockLanCerts.ps1 -OutputDirectory "$env:ProgramData\FocusLock\Certs"
```

Optional parameters:

| Parameter | Default | Description |
| :--- | :--- | :--- |
| `-OutputDirectory` | `%ProgramData%\FocusLock\Certs` | Output folder for `focuslock-ca.cer`, `focuslock-server.pfx`, and `focuslock-client.pfx`. |
| `-DnsNames` | `@($env:COMPUTERNAME, 'localhost')` | DNS Subject Alternative Names (SANs) embedded in the server certificate. |
| `-IpAddresses` | Auto-detected LAN IPv4s + `127.0.0.1` | IP SANs embedded in the server certificate. |
| `-ValidityDays` | `825` | Leaf certificate validity in days (30–3650). Root CA uses `max(ValidityDays, 3650)`. |
| `-HttpsPort` | `42832` | Port printed in the generated `appsettings.Local.json` snippet. |
| `-ClientName` | `FocusLock-Admin-Client` | Subject CN for the admin client mTLS certificate. |
| `-ServerPfxPassword` / `-ClientPfxPassword` | Random 24-char password | Optional `SecureString` passwords (auto-generated and printed once if omitted). |
| `-Force` | `$false` | Overwrite existing certificate artifacts. |

The script uses `New-SelfSignedCertificate`, exports the three artifacts, prints SHA-1 and SHA-256 thumbprints plus a ready-to-paste `appsettings.Local.json` snippet, and cleans up temporary entries from `Cert:\CurrentUser\My`.

### Step 2: Store the Server PFX Password & Lock Down Permissions

Store the server PFX password in a **Machine** environment variable so it is never stored in JSON files:

```powershell
[Environment]::SetEnvironmentVariable('Lan__ServerCertificatePassword', '<SERVER_PFX_PASSWORD>', 'Machine')
```

Restrict NTFS ACLs on `%ProgramData%\FocusLock\Certs` so only `SYSTEM` and `BUILTIN\Administrators` can read `focuslock-server.pfx`:

```powershell
icacls "$env:ProgramData\FocusLock\Certs" /inheritance:r /grant:r "SYSTEM:(OI)(CI)F" "Administrators:(OI)(CI)F"
```

### Step 3: Enable `Lan` in `LockService`'s `appsettings.Local.json`

Merge the `Lan` block printed by `New-FocusLockLanCerts.ps1` into the `appsettings.Local.json` located next to `LockService.exe`:

```json
{
  "Lan": {
    "Enabled": true,
    "ListenAddress": "0.0.0.0",
    "HttpsPort": 42832,
    "ServerCertificatePath": "C:\\ProgramData\\FocusLock\\Certs\\focuslock-server.pfx",
    "TrustedClientCaPath": "C:\\ProgramData\\FocusLock\\Certs\\focuslock-ca.cer",
    "AllowedClientThumbprints": [
      "<CLIENT_CERT_SHA256_THUMBPRINT>"
    ],
    "RequireClientCertificate": true,
    "WebAppEnabled": true
  }
}
```

Restart the service so it picks up the machine environment variable and new `Lan` config:

```powershell
Restart-Service -Name FocusLock
```

### Step 4: Configure the Windows Defender Firewall

Run from an **elevated 64-bit PowerShell**:

```powershell
# Enable inbound TCP 42832 strictly on Private networks from the local subnet
.\scripts\Set-FocusLockFirewall.ps1 -Action Enable -Port 42832 -RemoteAddress LocalSubnet

# Check current firewall rule status
.\scripts\Set-FocusLockFirewall.ps1 -Action Status

# Remove the firewall rule when LAN mode is no longer needed
.\scripts\Set-FocusLockFirewall.ps1 -Action Disable
```

> [!IMPORTANT]
> `Set-FocusLockFirewall.ps1` **refuses** `-Profile Public`, `-Profile Any`, and broad `-RemoteAddress` values (`Any`, `*`, `0.0.0.0/0`, `::/0`, `Internet`). You may supply an explicit private CIDR or static admin device IP (e.g. `-RemoteAddress 192.168.1.50/32`). Ensure your home Wi-Fi/Ethernet network is set to **Private** in Windows Network Settings.

---

## 4. Mobile Web PWA Pairing (`/app`)

`LockService` serves a self-contained, responsive Mobile Web PWA at `/app` (controlled by `Lan:WebAppEnabled`, default `true`).

> ℹ️ Browser **Web Crypto API** (`crypto.subtle`) requires a **secure context**: either `http://127.0.0.1:42831/app` (localhost) or `https://<pc-lan-ip>:42832/app` (LAN HTTPS). Plaintext HTTP over a LAN IP is neither served by FocusLock nor permitted by Web Crypto.

### Pairing a Phone or Tablet over Secure LAN

1. **Transfer certificates securely** (e.g., USB cable or local encrypted transfer; never email/cloud-share):
   - Copy `focuslock-ca.cer` and `focuslock-client.pfx` to your mobile device.
2. **Install certificates on the device**:
   - **Android**: *Settings → Security / Encryption & credentials → Install a certificate*:
     1. Install `focuslock-ca.cer` as a **CA certificate**.
     2. Install `focuslock-client.pfx` as a **VPN & app user certificate** (enter the client PFX password).
   - **iOS / iPadOS**:
     1. AirDrop or open `focuslock-ca.cer` and `focuslock-client.pfx` → *Settings → General → VPN & Device Management* to install both profiles.
     2. Enable full trust for the private CA under *Settings → General → About → Certificate Trust Settings*.
3. **Open the PWA**:
   - Navigate to `https://<PC_LAN_IP_OR_HOSTNAME>:42832/app` in Chrome/Edge (Android) or Safari (iOS).
   - When prompted by the browser, select the `FocusLock-Admin-Client` certificate.
4. **Provision the Shared Secret into the PWA**:
   - When provisioning your shared secret, export/copy the Base64 key once (or generate a fresh shared secret and provision Service + Controller + PWA together).
   - Tap the **Key** icon in `/app`, paste the 44-character Base64 shared secret, and tap **Save Key**.
   - The key is kept strictly in `sessionStorage` (wiped automatically when the tab closes, or immediately via **Lock / Clear Key**).
5. **Install to Home Screen**:
   - Use your browser's **Add to Home Screen** / **Install App** menu to launch FocusLock in standalone mode.

---

## 5. Multi-PC Controller Configuration (`LockController`)

`LockController` loads `appsettings.json`, merges optional gitignored `appsettings.Local.json` (in the application directory), and applies `FocusLock__*` environment variable overrides.

### Single-PC vs. Multi-PC Profiles

When `Profiles` is omitted, `LockController` creates a single `"Local PC"` profile from the top-level keys (`Transport`, `TargetHostname`, `Port`, `PipeName`, `SecretFile`, `SecretScope`).

To manage multiple PCs (e.g., local Named Pipe, local Loopback HTTP, and one or more remote PCs over LAN mTLS), create `LockController/appsettings.Local.json` (next to `LockController.exe`):

```json
{
  "ActiveProfileName": "This PC (Named Pipe)",
  "Theme": "Dark",
  "MinimizeToTrayOnClose": true,
  "PollIntervalSeconds": 2,
  "Profiles": [
    {
      "Name": "This PC (Named Pipe)",
      "Transport": "NamedPipe",
      "PipeName": "FocusLockControl",
      "SecretFile": "%LOCALAPPDATA%\\FocusLock\\Secrets\\controller.secret.dpapi",
      "SecretScope": "CurrentUser"
    },
    {
      "Name": "This PC (Loopback)",
      "Transport": "LoopbackHttp",
      "TargetHostname": "127.0.0.1",
      "Port": 42831,
      "SecretFile": "%LOCALAPPDATA%\\FocusLock\\Secrets\\controller.secret.dpapi",
      "SecretScope": "CurrentUser"
    },
    {
      "Name": "Kids Desktop (LAN)",
      "Transport": "LanMtls",
      "TargetHostname": "192.168.1.42",
      "LanHttpsPort": 42832,
      "SecretFile": "%LOCALAPPDATA%\\FocusLock\\Secrets\\kids-pc.secret.dpapi",
      "SecretScope": "CurrentUser",
      "ClientCertificatePath": "%LOCALAPPDATA%\\FocusLock\\Certs\\focuslock-client.pfx",
      "ClientCertificatePassword": "<CLIENT_PFX_PASSWORD>",
      "TrustedCaPath": "%LOCALAPPDATA%\\FocusLock\\Certs\\focuslock-ca.cer",
      "ServerThumbprint": "<OPTIONAL_SERVER_SHA1_THUMBPRINT>"
    }
  ]
}
```

#### Supported `LockController` Settings & Environment Overrides

| JSON Property | Env Variable | Allowed Values / Notes |
| :--- | :--- | :--- |
| `Transport` | `FocusLock__Transport` | `LoopbackHttp`, `NamedPipe`, `LanMtls` |
| `TargetHostname` | `FocusLock__TargetHostname` | Must be `127.0.0.1` for `LoopbackHttp`; hostname/IP for `LanMtls` |
| `Port` | `FocusLock__Port` | `1–65535` (default `42831`, used by `LoopbackHttp`) |
| `PipeName` | `FocusLock__PipeName` | Default `FocusLockControl` (used by `NamedPipe`) |
| `SecretFile` | `FocusLock__SecretFile` | Absolute path to DPAPI-protected 32-byte shared secret |
| `SecretScope` | `FocusLock__SecretScope` | `CurrentUser` or `LocalMachine` |
| `ActiveProfileName` | `FocusLock__ActiveProfileName` | Name matching an entry in `Profiles` |
| `Theme` | `FocusLock__Theme` | `Dark` or `Light` |
| `MinimizeToTrayOnClose` | `FocusLock__MinimizeToTrayOnClose` | `true` or `false` |
| `PollIntervalSeconds` | `FocusLock__PollIntervalSeconds` | `1–60` (default `2`) |

> [!TIP]
> For `LanMtls` profiles, supply at least one of `TrustedCaPath` or `ServerThumbprint` (40-char SHA-1 or 64-char SHA-256 hex thumbprint, or both for pinning + CA chain verification), plus `ClientCertificatePath`. Note that each remote PC can have its own unique shared secret protected into a separate `.dpapi` file via `Set-SharedSecret.ps1`.

---

## 6. Offline Emergency Recovery & Troubleshooting

### Running Offline Administrator Recovery (`Recover-TargetAccount.ps1`)

If the service cannot start, the secret is lost, `state.json` is corrupt, or the dashboard displays **Recovery Required**, recover the target account offline from an **elevated 64-bit PowerShell** under your separate local administrator account:

```powershell
# Production Windows Service (reads appsettings.Local.json next to binary or specified path)
.\scripts\Recover-TargetAccount.ps1 `
    -ConfigurationPath "C:\path\to\LockService\appsettings.Local.json" `
    -Environment Production

# Development console run (stop LockService with Ctrl+C first!)
.\scripts\Recover-TargetAccount.ps1 `
    -Environment Development `
    -StateDirectory "$env:LOCALAPPDATA\FocusLock-Enforcement"
```

Verify the account is re-enabled:

```powershell
Get-LocalUser -Name FocusLockTest | Select-Object Name, Enabled
```

#### What `Recover-TargetAccount.ps1` Does

1. Reads `TargetUsername`, `RecoveryAdminUsername`, and `StateDirectory` from JSON config + environment overrides (it accepts **no** arbitrary username parameter).
2. Validates the target is a local non-privileged Standard account (RID ≥ 1000, not in `Administrators`/`Backup Operators`/`Account Operators`/`Server Operators`, not the current user or recovery admin).
3. Stops any installed `FocusLock` or `LockService` Windows Service.
4. Acquires the exclusive `service.lock` lease (fails safely if a development console is still running).
5. Verifies any readable `state.json` username/SID matches the configuration (corrupt JSON is handled safely using the validated configured target).
6. Enables **only** the validated target account (`Enable-LocalUser -SID`) and verifies `Enabled = True`.
7. Archives `state.json` to `state.recovered.<UTC timestamp>.json`, appends a `RecoveryCompleted` entry to `audit\security-audit.jsonl`, and leaves the service **stopped** for administrator review.

### Troubleshooting Reference

| Symptom | Likely Cause | Resolution |
| :--- | :--- | :--- |
| Controller shows **Authentication error** while `/api/health` returns `ok` | Mismatched, missing, or wrong-scope DPAPI secret; or device clock differs by > 60 seconds. | Verify both copies came from the same 32-byte key, check `Authentication:Scope` (`LocalMachine` for `LocalSystem` service, `CurrentUser` for controller), and sync Windows/mobile clock. |
| Controller refuses connection on `NamedPipe` with access denied | `LockController` is running as a non-elevated Standard user. | Run `LockController` from an elevated administrator account (or use Loopback HTTP with an admin-provisioned secret). |
| `401 Authentication failed` after disk full or power cut | `nonce-cache.json` became corrupt (FocusLock fails closed). | Stop `LockService`, inspect/remove `<StateDirectory>\nonce-cache.json` (do **not** delete `state.json`), and restart `LockService`. |
| **Recovery Required** banner in Dashboard or PWA | Crash during `DisablePending`, `TargetUsername`/`TargetSid` mismatch, corrupt `state.json`, or enforcement disabled while an owned lock was active. | Run `scripts/Recover-TargetAccount.ps1` from an elevated 64-bit PowerShell, review `appsettings.Local.json`, then restart `LockService`. |
| `409 Conflict` when pressing **UNLOCK NOW** | Either a weekly schedule window or an exhausted daily quota still requires restriction. | Disable/adjust the schedule window or grant daily bonus time (`+15m` / `+30m` / `+60m`) before unlocking. |
| `Recover-TargetAccount.ps1` reports `State directory is in use` | A development `dotnet run --project LockService` console still holds `service.lock`. | Press `Ctrl+C` in the service console and re-run recovery. |
| Browser blocks `/app` on LAN with Web Crypto or TLS error | `focuslock-ca.cer` is not trusted, `focuslock-client.pfx` is missing/not in `AllowedClientThumbprints`, or IP/DNS SAN mismatch. | Re-check `New-FocusLockLanCerts.ps1` SANs (`-DnsNames`, `-IpAddresses`), verify client cert installation, and check `Application` Event Log (`FocusLock`) for rejected client thumbprint warnings. |

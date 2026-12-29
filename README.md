<div align="center">

<img src="docs/assets/logo.svg" alt="FocusLock" width="72" height="72" />

# FocusLock

**Safety-first timed Windows account restriction & parental control suite for .NET 9**

[![CI](https://img.shields.io/github/actions/workflow/status/kamenzh/FocusLock/ci.yml?branch=main&style=flat-square&label=CI)](https://github.com/kamenzh/FocusLock/actions/workflows/ci.yml)
[![Release](https://img.shields.io/github/v/release/kamenzh/FocusLock?style=flat-square&color=4f46e5)](https://github.com/kamenzh/FocusLock/releases/latest)
[![.NET 9](https://img.shields.io/badge/.NET-9.0-512BD4?style=flat-square)](https://dotnet.microsoft.com/download/dotnet/9.0)
[![Platform](https://img.shields.io/badge/Platform-Windows%2010%20%2F%2011-0078D6?style=flat-square)](#prerequisites)
[![Tests](https://img.shields.io/badge/Tests-450%20passing-16a34a?style=flat-square)](#1-build-and-run-tests)
[![License](https://img.shields.io/badge/License-MIT-334155?style=flat-square)](LICENSE)

[Capabilities](#capabilities) &nbsp;&middot;&nbsp;
[Architecture](#architecture) &nbsp;&middot;&nbsp;
[Quick Start](#quick-start) &nbsp;&middot;&nbsp;
[Deployment](#production-deployment) &nbsp;&middot;&nbsp;
[API Reference](#api-reference) &nbsp;&middot;&nbsp;
[Safety Model](#safety-model--non-goals)

</div>

---

FocusLock is a hardened Windows service (`LockService`), Fluent WPF desktop console (`LockController`), and self-hosted Mobile Web PWA (`/app`) built on .NET 9. It enforces timed lockouts, weekly schedules, and daily screen-time quotas on a single configured **Standard (non-administrator) local Windows account**, backed by crash-safe ownership tracking, bidirectional cryptographic authentication, and a guaranteed offline administrator recovery path.

## Capabilities

| Component | Highlights |
| :--- | :--- |
| **Account Enforcement** | Disables and re-enables a single local SAM account (`NetUserSetInfo` level 1008 with pre-existing `UF_LOCKOUT` detection), logs off interactive sessions (`WTSLogoffSession`), and delivers configurable pre-logoff countdown warnings via `WTSSendMessage` (0–600s, with immediate override). Strictly refuses to target `Administrators`, `Backup Operators`, `Account Operators`, `Server Operators`, built-in/system accounts (RID < 1000), the recovery admin, the service identity, or domain controllers. |
| **Zero-Trust Transport & Auth** | Bidirectional **HMAC-SHA256** request (`X-FocusLock-Signature`) and response (`X-FocusLock-Response-Signature`) signing, persistent replay cache (`nonce-cache.json`, ±60s clock skew), DPAPI secret storage (`CurrentUser` / `LocalMachine`) with encrypted in-memory caching, Admin-only Windows Named Pipe IPC (`\\.\pipe\FocusLockControl`), NTFS ACL enforcement, Kestrel limits + sliding-window rate limiting (120 req/min), and opt-in **LAN HTTPS + mTLS** (TLS 1.2/1.3, Client Auth EKU `1.3.6.1.5.5.7.3.2`). |
| **Composite Policy Engine** | 1-second bidirectional reconciliation loop combining **manual locks** (1–720 min) and **extensions** (`POST /api/lock/extend`, up to 24h cap), **DST-safe weekly schedules** (up to 28 windows with overnight wrap), and **daily active-session quotas** (`WTSActive` tracking, weekday/weekend limits 5–1,440 min, 14-day history, admin bonus grants 1–360 min). |
| **Fluent WPF Dashboard** | Dark & Light themes, 5 tabs (**Overview & Control**, **Weekly Schedule**, **Daily Quota & Usage**, **Security Audit Log**, and **Family & Phones** with a built-in scannable QR code generator), pure-WPF 14-day usage bar chart, **Multi-PC profile switcher** (`LoopbackHttp`, `NamedPipe`, `LanMtls`), live countdown & grace banners, and System Tray integration. |
| **Target Self-Dashboard (`FocusLock.Companion`)** | Zero-privilege Cyan/Emerald Fluent desktop & tray companion for the target user showing live daily time remaining, upcoming bedtime countdown, 14-day personal screen-time stats & under-limit streak, pre-lockout grace takeover, low-time tray alerts (15m / 5m), and voluntary **Self-Lock** via loopback-only `/api/target/*` — with zero secrets and no ability to unlock or shorten locks. |
| **Family Phone App & QR Pairing** | Multi-member DPAPI registry with per-member 256-bit HMAC keys, role-based access control (**Admin**, **Parent**, **Locker**), single-use 5-minute QR pairing codes (`FL-XXXX-XXXX`), instant 1-click revocation, optional no-`.pfx` Family HTTPS port (`42833`), 1-tap CA trust (`/app/ca.cer`), and an installable native-feel Mobile Web PWA (`/app`) with persistent phone sign-in. |
| **Tamper-Evident Audit & Recovery** | Dual SHA-256 **hash-chained JSONL** audit trails (`security-audit.jsonl` + state-only `state-audit.jsonl`) with auth-failure burst throttling (20/s), live chain verification (`GET /api/audit`), and secret-independent offline recovery (`scripts/Recover-TargetAccount.ps1`) that preserves the audit hash chain. |

---

## Architecture

```mermaid
flowchart LR
    subgraph Clients["Admin Clients"]
        WPF["LockController (WPF) · Multi-PC Profiles, Themes, Tray"]
        PWA["Mobile Web PWA (/app) · Web Crypto HMAC, sessionStorage"]
    end

    subgraph Transports["Kestrel Transports"]
        PIPE["Named Pipe (FocusLockControl · SYSTEM & Admins ACL)"]
        LOOP["Loopback HTTP (127.0.0.1:42831)"]
        MTLS["Opt-In LAN HTTPS + mTLS (:42832 · TLS 1.2/1.3 · Private FW)"]
    end

    subgraph Security["Zero-Trust Pipeline"]
        RL["Rate Limiter (120 req/min)"]
        AUTH["AuthenticationMiddleware (HMAC Verify · Replay · Response Sign)"]
        SEC["CachingSecretStore + DPAPI"]
    end

    subgraph Core["Engine (Single Semaphore Gate)"]
        LM["LockManager & Worker (1s)"]
        POL["CompositeRestrictionPolicy (Manual · Schedule · Daily Quota)"]
    end

    subgraph OS["Windows OS & Storage"]
        WIN["WindowsAccountManager + WtsSessionNotifier (SAM / WTS)"]
        STORE["Atomic JSON Stores (state · policies · nonces · service.lock)"]
        AUDIT["FileSecurityAudit (SHA-256 Hash-Chained JSONL)"]
    end

    WPF --> PIPE & LOOP & MTLS
    PWA --> LOOP & MTLS
    PIPE & LOOP & MTLS --> RL --> AUTH --> LM
    AUTH <--> SEC
    AUTH --> AUDIT
    LM <--> POL
    LM --> WIN
    LM <--> STORE
    LM --> AUDIT
```

### Two-Phase Crash-Safe Enforcement State Machine

FocusLock persists durable intent before mutating any Windows account and never re-enables an account it cannot prove it disabled.

```mermaid
stateDiagram-v2
    [*] --> Unlocked

    Unlocked --> GraceWarning : Lock with active session (GracePeriodSeconds > 0)
    GraceWarning --> Unlocked : Early unlock or policy clears
    GraceWarning --> DisablePending : Grace countdown expires

    Unlocked --> DisablePending : Immediate lock or no active session
    DisablePending --> Unlocked : Disable fails & target verified enabled (safe rollback)
    DisablePending --> AccountDisabledByFocusLock : Disable verified, ownership saved, WTS sessions logged off
    DisablePending --> RecoveryRequired : Crash mid-disable or uncertain outcome

    AccountDisabledByFocusLock --> Unlocked : Timer/policy ends or early unlock, re-enabled & verified
    AccountDisabledByFocusLock --> RecoveryRequired : SID/name conflict, mode mismatch, or enable verify fails

    RecoveryRequired --> Unlocked : Offline admin runs scripts/Recover-TargetAccount.ps1
```

> [!NOTE]
> Full protocol specifications, canonical HMAC wire formats, ACL rules, DST schedule evaluation, and hash-chain verification details live in **[docs/ARCHITECTURE.md](docs/ARCHITECTURE.md)**.

---

## Quick Start

### Prerequisites

- **Windows 10 / 11** (64-bit)
- **[.NET 9 SDK](https://dotnet.microsoft.com/download/dotnet/9.0)** (includes Windows Desktop Runtime for WPF)
- **64-bit Windows PowerShell 5.1+**

### 1. Build and Run Tests

All **450** automated tests (**338** in `LockService.Tests` + **76** in `LockController.Tests` + **36** in `FocusLock.Companion.Tests`) run against fake account managers and temporary directories — they never modify real Windows accounts.

```powershell
dotnet restore FocusLock.sln
dotnet build FocusLock.sln --configuration Release
dotnet test FocusLock.sln --configuration Release --no-build
```

### 2. Provision DPAPI Shared Secrets

Generate a 32-byte key and protect both local copies under your Windows identity without writing plaintext keys to disk or shell history:

```powershell
.\scripts\Generate-SharedSecret.ps1 | .\scripts\Set-SharedSecret.ps1 -For Both
```

### 3. Run Locally in Safe Timer-Only Mode

Start `LockService` against an isolated development state directory with Windows account enforcement disabled:

```powershell
dotnet run --project LockService --launch-profile LockService -- `
    --Service:StateDirectory="$env:LOCALAPPDATA\FocusLock-Dev" `
    --AccountEnforcement:Enabled=false `
    --AccountEnforcement:DryRun=true
```

### 4. Launch `LockController` or Open the Web PWA

In a second terminal under the same Windows account:

```powershell
dotnet run --project LockController
```

Verify the endpoints directly:

- **Health check:** `http://127.0.0.1:42831/api/health` → `{"status":"ok"}`
- **Mobile Web PWA:** `http://127.0.0.1:42831/app`
- **Replay protection check:** `.\scripts\Test-ReplayProtection.ps1` (expects `HTTP 200` with `X-FocusLock-Response-Signature`, followed by `HTTP 401` on replay)

---

## Production Deployment

To install FocusLock as an automatic `LocalSystem` Windows Service staged in ACL-hardened `%ProgramFiles%\FocusLock`, enable opt-in LAN mTLS, or pair remote devices, see the full operational runbook in **[docs/DEPLOYMENT.md](docs/DEPLOYMENT.md)**.

```powershell
# 1. Publish LockService
dotnet publish LockService/LockService.csproj -c Release -r win-x64 --self-contained false

# 2. Install as a LocalSystem Windows Service (validate with DryRun first)
.\scripts\Install-FocusLockService.ps1 `
    -TargetUsername "FocusLockTest" `
    -RecoveryAdminUsername "YourAdminUser" `
    -EnableEnforcement `
    -DryRun:$true `
    -GracePeriodSeconds 60 `
    -GenerateSecret

# 3. (Optional) Mint private Root CA + Server/Client mTLS certs for LAN & PWA
.\scripts\New-FocusLockLanCerts.ps1

# 4. (Optional) Open LAN HTTPS strictly on Private networks (LocalSubnet)
.\scripts\Set-FocusLockFirewall.ps1 -Action Enable -Port 42832 -RemoteAddress LocalSubnet

# 5. Safe uninstall (stops service, acquires lease, recovers active lock before removal)
.\scripts\Uninstall-FocusLockService.ps1 -RecoverTarget
```

---

## API Reference

All `/api/*` endpoints except `/api/health` require valid HMAC-SHA256 headers (`X-FocusLock-Timestamp`, `X-FocusLock-Nonce`, `X-FocusLock-Signature`), reject query strings, enforce sliding-window rate limits (120 req/min), and return an authenticated `X-FocusLock-Response-Signature` header.

| Method | Path | Auth | Request Body | Response / Behavior |
| :--- | :--- | :---: | :--- | :--- |
| `GET` | `/api/health` | Public | Empty | `200 OK` `{ "status": "ok" }` |
| `GET` | `/api/status` | HMAC | Empty | `200 OK` `LockStatus` (state, countdown, grace, active restrictions, quota, transports) |
| `POST` | `/api/lock` | HMAC | `{ "durationMinutes": 1..720, "immediate": false }` | `200 OK` `LockStatus`; starts grace countdown or locks immediately |
| `POST` | `/api/lock/extend` | HMAC | `{ "additionalMinutes": 1..720 }` | `200 OK` `LockStatus`; extends active lock up to 24h total remaining |
| `POST` | `/api/unlock` | HMAC | Empty | `200 OK` `LockStatus`; cancels grace or ends manual lock (`409` if schedule/quota remains active) |
| `GET` | `/api/policies/schedule` | HMAC | Empty | `200 OK` `SchedulePolicyConfig` |
| `PUT` | `/api/policies/schedule` | HMAC | `SchedulePolicyConfig` (max 28 `HH:mm` windows) | `200 OK` saved config; reconciles immediately |
| `GET` | `/api/policies/quota` | HMAC | Empty | `200 OK` `DailyQuotaStatus` (config, today's summary, 14-day history) |
| `PUT` | `/api/policies/quota` | HMAC | `DailyQuotaConfig` (limits 5..1440 min) | `200 OK` `DailyQuotaStatus`; reconciles immediately |
| `POST` | `/api/policies/bonus` | HMAC | `{ "minutes": 1..360 }` | `200 OK` `DailyQuotaStatus`; adds bonus minutes and unlocks if quota was the sole restriction |
| `GET` | `/api/audit` | HMAC | Empty | `200 OK` `AuditLogResponse` (`chainValid`, `verifiedEntries`, `brokenAtIndex`, latest 100 entries) |
| `GET` | `/api/family/members` | HMAC (`Admin`) | Empty | `200 OK` `FamilyMemberListResponse` (paired family roster + Family Portal info) |
| `POST` | `/api/family/members` | HMAC (`Admin`) | `{ "displayName": "...", "role": "Admin\|Parent\|Locker" }` | `200 OK` `FamilyInviteResponse` (single-use 5-min `FL-XXXX-XXXX` code & QR path) |
| `POST` | `/api/family/members/{id}/invite` | HMAC (`Admin`) | Empty | `200 OK` `FamilyInviteResponse` (rotates member key & issues fresh QR code) |
| `DELETE` | `/api/family/members/{id}` | HMAC (`Admin`) | Empty | `200 OK` `ApiResult` (permanently revokes member immediately) |
| `POST` | `/api/family/pair` | One-Time Code | `{ "pairingCode": "FL-XXXX-XXXX" }` | `200 OK` `PairFamilyDeviceResponse` (burns code atomically; rate-limited 10/min) |
| `GET` | `/api/target/dashboard` | Localhost Only | Empty | `200 OK` `TargetDashboardDto` (remaining quota, next bedtime, 14-day stats, streak; `403` from LAN) |
| `POST` | `/api/target/self-lock` | Localhost Only | `{ "durationMinutes": 1..480, "reason": "..." }` | `200 OK` `TargetSelfLockResponse` (locks or extends only; never unlocks or shortens; `403` from LAN) |
| `GET` | `/app/ca.cer` | Public\* | — | Public FocusLock Root CA DER certificate for 1-tap iPhone/Android HTTPS trust |
| `GET` | `/app` | Public\* | — | Embedded Mobile Web PWA (`no-store`, strict CSP, `X-Frame-Options: DENY`) |
| `GET` | `/app/manifest.json` | Public\* | — | PWA Web App Manifest |
| `GET` | `/app/sw.js` | Public\* | — | Shell-only Service Worker (`Service-Worker-Allowed: /app`; bypasses `/api/*`) |
| `GET` | `/app/icon.svg` | Public\* | — | Vector PWA icon |

*\*On the opt-in LAN HTTPS endpoint (`:42832`), Kestrel enforces **mutual TLS** (`RequireClientCertificate = true`) before serving `/app*` or `/api/*`.*

<details>
<summary><strong>Canonical HMAC-SHA256 Wire Format</strong></summary>

**Request signature** (`X-FocusLock-Signature` = Base64 HMAC-SHA256 over UTF-8 LF-delimited canonical string, no BOM, no trailing newline):

```text
FocusLock-HMAC-SHA256-v1
<HTTP_METHOD_UPPERCASE>
<EXACT_REQUEST_PATH>
<UNIX_SECONDS_UTC>
<64_HEX_NONCE>
<LOWERCASE_SHA256_HEX_OF_RAW_BODY>
```

**Response signature** (`X-FocusLock-Response-Signature` = Base64 HMAC-SHA256 bound to the caller's request nonce):

```text
FocusLock-HMAC-SHA256-Response-v1
<HTTP_STATUS_CODE>
<REQUEST_64_HEX_NONCE>
<LOWERCASE_SHA256_HEX_OF_RESPONSE_BODY>
```

</details>

**Error codes:** `400 Bad Request` (validation/JSON), `401 Unauthorized` (auth/replay/skew), `409 Conflict` (safety/policy refusal), `429 Too Many Requests` (rate limit), `503 Service Unavailable` (persistence/signing error).

---

## Safety Model & Non-Goals

FocusLock is engineered so a bug, crash, or misconfiguration cannot lock an administrator out of their machine:

- **Privileged accounts are off-limits** — Resolves localized group names by SID (`NetUserGetLocalGroups`, including indirect membership) and refuses `BUILTIN\Administrators` (`S-1-5-32-544`), `Backup Operators` (`S-1-5-32-551`), `Account Operators` (`S-1-5-32-548`), `Server Operators` (`S-1-5-32-549`), built-in/system SIDs (RID < 1000), `RecoveryAdminUsername`, the service identity, and domain controllers.
- **No unowned mutations** — Refuses to take ownership of an already-disabled account or clear a pre-existing Windows password lockout (`UF_LOCKOUT`), and refuses to re-enable any account unless `state.json` proves FocusLock disabled it with a matching username and SID.
- **Safe defaults** — Ships with `AccountEnforcement:Enabled = false`, `DryRun = true`, and `Lan:Enabled = false`.
- **Guaranteed offline recovery** — `scripts/Recover-TargetAccount.ps1` runs from an elevated 64-bit PowerShell prompt with no HMAC key, running service, or network required. It resolves the service configuration, acquires `service.lock`, re-enables only the verified configured Standard account, appends a hash-chained `RecoveryCompleted` entry to both audit logs, and archives `state.json`.
- **Explicit non-goals** — FocusLock never runs arbitrary commands, never accepts target usernames over HTTP, never obstructs uninstallation, and never touches Safe Mode, WinRE, BitLocker, UEFI/BIOS, or security software.

---

## Project Layout

```text
FocusLock.sln
├── Shared/                # DTOs, RequestSigning (HMAC v1), DPAPI & CachingSecretStore, API client & transports
├── LockService/           # ASP.NET Core Windows Service, IPC/mTLS, LockManager, Policy Engine, SAM/WTS, Audit, /app PWA
├── LockController/            # Fluent WPF Dashboard (Dark/Light, 5 tabs + QR pairing, 14-day chart, Multi-PC, Tray)
├── FocusLock.Companion/       # Zero-privilege Target Self-Dashboard & Tray App (daily remaining time, stats, self-lock)
├── LockService.Tests/         # 338 automated security, enforcement, policy, RBAC, pairing, target API & PWA tests
├── LockController.Tests/      # 76 automated ViewModel, QR pairing, profile/settings, transport & formatting tests
├── FocusLock.Companion.Tests/ # 36 automated Companion ViewModel, low-time alert & settings tests
├── scripts/               # Secret setup, service install/uninstall, mTLS PKI, Firewall, replay test, offline recovery
└── docs/                  # ARCHITECTURE.md, DEPLOYMENT.md, and SVG brand assets
```

## Documentation

| Document | Contents |
| :--- | :--- |
| [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) | Threat model, HMAC v1 wire spec, Named Pipe & NTFS ACLs, LAN mTLS, two-phase enforcement, policy engine, hash-chained audit |
| [docs/DEPLOYMENT.md](docs/DEPLOYMENT.md) | Local dev setup, Windows Service install/uninstall, LAN mTLS PKI & Firewall, Mobile PWA pairing, Multi-PC profiles, offline recovery |
| [SECURITY.md](SECURITY.md) | Safety philosophy, supported versions, vulnerability reporting |
| [CONTRIBUTING.md](CONTRIBUTING.md) | Local prerequisites, testing rules, pull request standards |
| [CHANGELOG.md](CHANGELOG.md) | Release notes for v1.0.0 |
| [LICENSE](LICENSE) | MIT License |

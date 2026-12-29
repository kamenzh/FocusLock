<div align="center">

# 🔒 FocusLock

**Safety-first timed Windows account restriction & parental control suite for .NET 9**

*Zero-trust HMAC & mTLS security · Composite Schedules & Daily Quotas · Modern Fluent WPF Dashboard · Embedded Mobile Web PWA · Offline Admin Recovery*

[![FocusLock CI](https://github.com/kamenzh/FocusLock/actions/workflows/ci.yml/badge.svg)](https://github.com/kamenzh/FocusLock/actions/workflows/ci.yml)
[![.NET 9](https://img.shields.io/badge/.NET-9.0-512BD4?logo=dotnet&logoColor=white)](https://dotnet.microsoft.com/download/dotnet/9.0)
[![Windows 10/11](https://img.shields.io/badge/Windows-10%20%2F%2011-0078D6?logo=windows&logoColor=white)](#prerequisites)
[![Tests](https://img.shields.io/badge/Tests-351%20Passing-2ea44f)](#1-build-and-run-automated-tests)
[![License: MIT](https://img.shields.io/badge/License-MIT-green.svg)](LICENSE)

[Architecture](docs/ARCHITECTURE.md) · [Deployment Guide](docs/DEPLOYMENT.md) · [API Reference](#api-reference) · [Security Policy](SECURITY.md) · [Changelog](CHANGELOG.md)

</div>

---

FocusLock is a hardened, open-source Windows service (`LockService`), Fluent WPF desktop console (`LockController`), and self-hosted Mobile Web PWA (`/app`) built on **.NET 9**. It lets a local administrator enforce timed restrictions, weekly schedules, and daily screen-time quotas on a single configured **Standard (non-administrator) local Windows account** — with crash-safe ownership tracking, cryptographic request/response authentication, and a guaranteed offline recovery path.

## ✨ Highlights

| Area | Capabilities |
| :--- | :--- |
| **🛡️ Safety-First Windows Enforcement** | Local SAM account disable/enable (`NetUserSetInfo` level 1008 with pre-existing `UF_LOCKOUT` protection), WTS interactive session logoff (`WTSLogoffSession`), configurable pre-logoff `WTSSendMessage` grace warnings (0–600s + immediate override), and strict refusal to touch `BUILTIN\Administrators`, `Backup Operators`, `Account Operators`, `Server Operators`, built-in/system accounts (RID < 1000), recovery admin, service identity, or domain controllers. |
| **🔐 Zero-Trust Local & LAN Security** | Bidirectional **HMAC-SHA256** request (`X-FocusLock-Signature`) and response (`X-FocusLock-Response-Signature`) signing, persistent SHA-256 nonce replay cache (`nonce-cache.json`, ±60s clock skew), DPAPI secret storage (`CurrentUser` / `LocalMachine`), Admin-only Windows Named Pipe IPC (`\\.\pipe\FocusLockControl`), NTFS directory ACL hardening, Kestrel limits + sliding-window rate limiting (120 req/min), and opt-in **LAN HTTPS + mTLS** (TLS 1.2/1.3). |
| **⚙️ Composite Policy Engine** | Bidirectional 1-second reconciliation combining **manual locks** (1–720 min) & **lock extensions** (`POST /api/lock/extend`, up to 24h cap), **weekly DST-safe schedules** (up to 28 windows with overnight wrap), and **daily active-session usage quotas** (weekday/weekend limits 5–1,440 min, 14-day history, admin bonus grants 1–360 min). |
| **🖥️ Modern Fluent WPF Dashboard** | Dark & Light themes, 4 views (**Overview & Control**, **Weekly Schedule**, **Daily Quota & Usage**, **Security Audit Log**), pure-WPF 14-day usage bar chart, **Multi-PC profile switcher** (`LoopbackHttp`, `NamedPipe`, `LanMtls`), live countdown & grace banners, and System Tray support. |
| **📱 Embedded Mobile Web PWA** | Served directly by `LockService` at `/app` with installable manifest, service worker (never caches `/api/*`), strict CSP & anti-framing headers, and browser **Web Crypto API** (`SubtleCrypto`) HMAC-SHA256 request signing + response signature verification using ephemeral `sessionStorage` keys. |
| **📜 Tamper-Evident Audit & Offline Recovery** | Dual SHA-256 **hash-chained JSONL** audit trails (`security-audit.jsonl` + state-only `state-audit.jsonl`) with auth-failure burst throttling (20/s), live chain verification via `GET /api/audit`, and secret-independent offline administrator recovery via `scripts/Recover-TargetAccount.ps1`. |

---

## 🏗️ System Architecture

```mermaid
flowchart LR
    subgraph Clients["Admin Clients"]
        WPF["LockController (Fluent WPF) - Multi-PC Profiles, Themes, Tray"]
        PWA["Mobile Web PWA (/app) - Web Crypto HMAC, sessionStorage"]
    end

    subgraph Transports["Secured Kestrel Transports"]
        PIPE["Named Pipe IPC (FocusLockControl - SYSTEM & Admins ACL)"]
        LOOP["Loopback HTTP (127.0.0.1:42831)"]
        MTLS["Opt-In LAN HTTPS + mTLS (Port 42832, TLS 1.2/1.3, Private FW)"]
    end

    subgraph Security["Zero-Trust Pipeline"]
        RL["Sliding-Window Rate Limiter (120 req/min per IP or Pipe)"]
        AUTH["AuthenticationMiddleware (HMAC Verify, Replay Check, Response Sign)"]
        SEC["CachingSecretStore + DPAPI (CurrentUser / LocalMachine)"]
    end

    subgraph Core["FocusLock Engine (Single Semaphore Gate)"]
        LM["LockManager & Worker (1s)"]
        POL["CompositeRestrictionPolicy (ManualLock, Schedule, DailyQuota)"]
    end

    subgraph OSAndStore["Windows OS & Atomic Persistence"]
        WIN["WindowsAccountManager + WtsSessionNotifier (SAM & WTS)"]
        STORE["Atomic JSON Stores (state.json, policies.json, nonce-cache.json, service.lock)"]
        AUDIT["FileSecurityAudit (SHA-256 Hash-Chained JSONL)"]
    end

    WPF --> PIPE
    WPF --> LOOP
    WPF --> MTLS
    PWA --> LOOP
    PWA --> MTLS

    PIPE --> RL
    LOOP --> RL
    MTLS --> RL
    RL --> AUTH
    AUTH <--> SEC
    AUTH --> LM

    LM <--> POL
    LM --> WIN
    LM <--> STORE
    LM --> AUDIT
    AUTH --> AUDIT
```

### Two-Phase Crash-Safe Enforcement State Machine

FocusLock never mutates a Windows account without first persisting durable intent, and never re-enables an account it cannot prove it disabled.

```mermaid
stateDiagram-v2
    [*] --> Unlocked

    Unlocked --> GraceWarning : Manual or policy lock with active session (GracePeriodSeconds > 0)
    GraceWarning --> Unlocked : Early unlock (GraceCancelled) or policy clears
    GraceWarning --> DisablePending : Grace countdown expires

    Unlocked --> DisablePending : Immediate lock or no active session (Real Enforcement)
    DisablePending --> Unlocked : Disable fails and target verified still enabled (safe rollback)
    DisablePending --> AccountDisabledByFocusLock : Disable verified, ownership persisted, WTS sessions logged off
    DisablePending --> RecoveryRequired : Crash mid-disable or uncertain outcome

    AccountDisabledByFocusLock --> Unlocked : Timer or policy ends or early unlock, target re-enabled and verified
    AccountDisabledByFocusLock --> RecoveryRequired : SID/username conflict, mode mismatch, or enable verify fails

    RecoveryRequired --> Unlocked : Offline admin runs scripts/Recover-TargetAccount.ps1
```

> 📖 See [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) for the complete wire format, canonical HMAC signing specification, Named Pipe & NTFS ACL design, DST-safe schedule merging, and hash-chain verification algorithm.

---

## 🚀 Quick Start (5-Minute Local Timer-Only Test)

### Prerequisites

- **Windows 10 / 11** (64-bit)
- **[.NET 9 SDK](https://dotnet.microsoft.com/download/dotnet/9.0)** (includes Windows Desktop Runtime for WPF)
- **64-bit Windows PowerShell 5.1+**

### 1. Build and Run Automated Tests

All **351** automated tests (**286** in `LockService.Tests` + **65** in `LockController.Tests`) use fake account managers and temporary directories — they **never** disable or modify real Windows accounts.

```powershell
dotnet restore FocusLock.sln
dotnet build FocusLock.sln
dotnet test FocusLock.sln
```

### 2. Provision the Shared Secret (DPAPI)

Generate a cryptographically random 32-byte key and protect both the service and controller copies under your Windows identity without writing plaintext to disk or shell history:

```powershell
.\scripts\Generate-SharedSecret.ps1 | .\scripts\Set-SharedSecret.ps1 -For Both
```

This creates DPAPI `CurrentUser`-encrypted files inside an ACL-restricted `%LOCALAPPDATA%\FocusLock\Secrets\` folder (`service.secret.dpapi` and `controller.secret.dpapi`).

### 3. Start `LockService` in Safe Timer-Only Mode

Run the service against an isolated development state directory with Windows account enforcement disabled:

```powershell
dotnet run --project LockService --launch-profile LockService -- --Service:StateDirectory="$env:LOCALAPPDATA\FocusLock-Dev" --AccountEnforcement:Enabled=false --AccountEnforcement:DryRun=true
```

### 4. Launch `LockController` & Open the Mobile Web PWA

In a second terminal under the same Windows user:

```powershell
dotnet run --project LockController
```

You can also verify the service, replay protection, and embedded Web PWA directly:

- **Public Health Check**: `http://127.0.0.1:42831/api/health` → `{"status":"ok"}`
- **Embedded Mobile Web PWA**: `http://127.0.0.1:42831/app` (paste a Base64 secret in the Key modal to sign requests in-browser via Web Crypto)
- **Replay Protection Check**:

```powershell
.\scripts\Test-ReplayProtection.ps1
```

Expect `HTTP 200` on the first signed `GET /api/status` (with `X-FocusLock-Response-Signature`) and `HTTP 401` on the identical replay.

---

## 🏭 Production Windows Service & Secure LAN Deployment

When you are ready to run FocusLock automatically as a `LocalSystem` Windows Service with real enforcement, Named Pipe IPC, or opt-in LAN mTLS, follow the step-by-step runbook in **[docs/DEPLOYMENT.md](docs/DEPLOYMENT.md)**.

Quick reference commands (run from an **elevated 64-bit PowerShell**):

```powershell
# 1. Publish LockService
dotnet publish LockService/LockService.csproj -c Release -r win-x64 --self-contained false

# 2. Install as LocalSystem Windows Service (start in DryRun first!)
.\scripts\Install-FocusLockService.ps1 `
    -TargetUsername "FocusLockTest" `
    -RecoveryAdminUsername "YourAdminUser" `
    -EnableEnforcement `
    -DryRun:$true `
    -GracePeriodSeconds 60 `
    -GenerateSecret

# 3. (Optional) Mint private Root CA + Server/Client mTLS certs for LAN & Mobile PWA
.\scripts\New-FocusLockLanCerts.ps1

# 4. (Optional) Allow LAN HTTPS strictly on Private networks (LocalSubnet)
.\scripts\Set-FocusLockFirewall.ps1 -Action Enable -Port 42832 -RemoteAddress LocalSubnet

# 5. Safe uninstall (automatically recovers an active lock before removing service)
.\scripts\Uninstall-FocusLockService.ps1 -RecoverTarget
```

---

## 📡 API Reference

All `/api/*` endpoints except `/api/health` require valid HMAC-SHA256 headers (`X-FocusLock-Timestamp`, `X-FocusLock-Nonce`, `X-FocusLock-Signature`), reject query strings, are rate-limited (120 requests/min sliding window), and return an `X-FocusLock-Response-Signature` header verified by both `FocusLockApiClient` and the `/app` PWA.

| Method | Path | Auth | Request Body | Response / Behavior |
| :--- | :--- | :---: | :--- | :--- |
| `GET` | `/api/health` | Public | Empty | `200 OK` `{ "status": "ok" }` (no sensitive metadata) |
| `GET` | `/api/status` | HMAC | Empty | `200 OK` `LockStatus` (state, countdown, grace warning, active restrictions, daily quota summary, transport flags) |
| `POST` | `/api/lock` | HMAC | `{ "durationMinutes": 1..720, "immediate": false }` | `200 OK` `LockStatus`; starts grace countdown (if configured & active session & `!immediate`) or enforces lock immediately |
| `POST` | `/api/lock/extend` | HMAC | `{ "additionalMinutes": 1..720 }` | `200 OK` `LockStatus`; extends an active manual lock up to 1,440 min (24h) total remaining |
| `POST` | `/api/unlock` | HMAC | Empty | `200 OK` `LockStatus`; cancels grace warning or ends manual lock early (refuses `409` if schedule/quota still restricts or recovery is required) |
| `GET` | `/api/policies/schedule` | HMAC | Empty | `200 OK` `SchedulePolicyConfig` (`enabled`, `timeZoneId`, `restrictedWindows`) |
| `PUT` | `/api/policies/schedule` | HMAC | `SchedulePolicyConfig` (max 28 `HH:mm` windows) | `200 OK` saved `SchedulePolicyConfig`; immediately reconciles enforcement |
| `GET` | `/api/policies/quota` | HMAC | Empty | `200 OK` `DailyQuotaStatus` (config, today's summary, 14-day `history`) |
| `PUT` | `/api/policies/quota` | HMAC | `DailyQuotaConfig` (limits 5..1440 min) | `200 OK` `DailyQuotaStatus`; immediately reconciles enforcement |
| `POST` | `/api/policies/bonus` | HMAC | `{ "minutes": 1..360 }` | `200 OK` `DailyQuotaStatus`; adds bonus allowance for today and unlocks if quota was the only restriction |
| `GET` | `/api/audit` | HMAC | Empty | `200 OK` `AuditLogResponse` (`chainValid`, `verifiedEntries`, `brokenAtIndex`, up to 100 latest entries) |
| `GET` | `/app` | Public* | — | Embedded Mobile Web PWA HTML (`Cache-Control: no-store`, strict CSP, `X-Frame-Options: DENY`). Disabled when `Lan:WebAppEnabled=false` |
| `GET` | `/app/manifest.json` | Public* | — | PWA Web App Manifest (`application/manifest+json`) |
| `GET` | `/app/sw.js` | Public* | — | PWA Service Worker (caches shell assets only; never intercepts `/api/*`) |
| `GET` | `/app/icon.svg` | Public* | — | Vector PWA shield icon (`image/svg+xml`) |

*\*On the opt-in LAN HTTPS endpoint (`:42832`), Kestrel enforces **mutual TLS** (`RequireClientCertificate = true`) at the TLS handshake before serving `/app*` or `/api/*`.*

**Standard Error Responses:** `401 Unauthorized` (`Authentication failed.` for all auth/replay/skew failures), `400 Bad Request` (validation/JSON errors), `409 Conflict` (enforcement/safety refusal), `429 Too Many Requests` (rate limit), `503 Service Unavailable` (state persistence or signing failure).

---

## 🛡️ Safety Guarantees & Explicit Non-Goals

FocusLock is intentionally designed so a bug, crash, or misconfiguration can **never** lock an administrator out of their own computer:

- **Privileged Accounts Are Off-Limits**: Validates via localized SID resolution (`NetUserGetLocalGroups`, including indirect group membership) and refuses `BUILTIN\Administrators` (`S-1-5-32-544`), `Backup Operators` (`S-1-5-32-551`), `Account Operators` (`S-1-5-32-548`), `Server Operators` (`S-1-5-32-549`), built-in/system accounts (RID < 1000), the configured `RecoveryAdminUsername`, the running service identity, and domain controllers.
- **No Unowned Account Mutations**: Refuses to lock an account that is already disabled, and refuses to re-enable an account unless `state.json` proves FocusLock disabled it (`AccountDisabledByFocusLock = true`) with a matching username and SID.
- **Safe Defaults**: Ships with `AccountEnforcement:Enabled = false`, `DryRun = true`, and `Lan:Enabled = false`.
- **Guaranteed Offline Recovery**: `scripts/Recover-TargetAccount.ps1` runs from an elevated 64-bit PowerShell session without needing HMAC keys, the running service, or network access. It validates the configured Standard account, stops the service, acquires `service.lock`, re-enables only the configured target, verifies it is enabled, and archives `state.json`.
- **Explicit Non-Goals**: FocusLock **never** executes arbitrary commands or kills arbitrary processes, **never** accepts usernames over HTTP, **never** blocks uninstall, and **never** alters Safe Mode, Windows Recovery Environment (WinRE), BitLocker, UEFI/BIOS, or security software.

---

## 📂 Repository Layout

```text
FocusLock.sln
├── Shared/                   # DTOs, RequestSigning (HMAC v1), DPAPI & CachingSecretStore, FocusLockApiClient & Transports
├── LockService/              # ASP.NET Core Windows Service, Kestrel IPC/mTLS, LockManager, Policy Engine, SAM/WTS, Audit, /app PWA
├── LockController/           # Fluent WPF Dashboard (Dark/Light, 4 tabs, 14-day chart, Multi-PC profiles, System Tray)
├── LockService.Tests/        # 286 automated security, enforcement, policy, LAN mTLS, PWA, and persistence tests
├── LockController.Tests/     # 65 automated ViewModel, profile/settings, transport, and formatting tests
├── scripts/                  # Secret provisioning, Windows Service install/uninstall, mTLS PKI, Firewall, Replay test, Recovery
└── docs/                     # ARCHITECTURE.md & DEPLOYMENT.md
```

---

## 📚 Documentation & Links

- **[docs/ARCHITECTURE.md](docs/ARCHITECTURE.md)** — Security model, HMAC request/response wire format, Named Pipe & NTFS ACLs, LAN mTLS, two-phase account ownership, composite policy reconciliation, and hash-chained audit format.
- **[docs/DEPLOYMENT.md](docs/DEPLOYMENT.md)** — Step-by-step setup for Local Dev, Production Windows Service install/uninstall, Secure LAN mTLS + Firewall, Mobile Web PWA pairing, Multi-PC Controller profiles, and Offline Emergency Recovery.
- **[SECURITY.md](SECURITY.md)** — Safety philosophy, supported versions, and vulnerability reporting.
- **[CONTRIBUTING.md](CONTRIBUTING.md)** — Development workflow, testing rules, and code style guidelines.
- **[CHANGELOG.md](CHANGELOG.md)** — Full release history for v1.0.0.
- **[LICENSE](LICENSE)** — MIT License.

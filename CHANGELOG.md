# Changelog

All notable changes to FocusLock are documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [1.1.0] - 2026-12-29

### Added
- **Target Self-Dashboard (`FocusLock.Companion`)**: Zero-privilege Cyan/Emerald Fluent WPF desktop + system tray app for the target user featuring live daily remaining-time display, upcoming bedtime countdown, pre-lockout grace warning takeover (auto-switching to tab 0), voluntary self-lock presets & confirmation dialog, 4 personal stat cards (used today, 7-day average, under-limit streak, self-locks completed), 14-day screen-time bar chart, weekly schedule view, and once-per-day 15m/5m low-time tray alerts.
- **Loopback-Only Target API (`/api/target/*`)**: Least-privilege `GET /api/target/dashboard` and `POST /api/target/self-lock` strictly blocked (`403`) over LAN/HTTPS, tracking durable self-lock counts & minutes in `policies.json` while forbidding unlocking, shortening active locks, or modifying policies.
- **Companion Installer (`scripts/Install-FocusLockCompanion.ps1`)**: Admin installer staging `FocusLock.Companion` into `%ProgramFiles%\FocusLock\Companion` with hardened read-only ACLs for Standard users and automatic login tray startup shortcut.
- **Multi-Member Family Phone Pairing & RBAC**: DPAPI-encrypted `FamilyMemberStore` with per-member 256-bit HMAC keys (`X-FocusLock-Member`), role-based permissions (`Admin`, `Parent`, `Locker`) with HMAC-signed `403 Forbidden` responses, single-use 5-minute `FL-XXXX-XXXX` pairing codes (`POST /api/family/pair`), key rotation on re-issue, instant permanent revocation, opt-in Family HTTPS port (`Lan:FamilyHttpsPort = 42833`) eliminating `.pfx` friction on phones, and hardened public DER CA download (`GET /app/ca.cer`).
- **Native-Feel Family Mobile Phone App (`/app`)**: Upgraded Mobile Web PWA with 1-tap QR auto-pairing (`?pair=...`), persistent sign-in, role-aware navigation & controls, guided iPhone/Android CA trust + Home Screen install modal, and full HMAC response verification (including signed `403`s).
- **`LockController` "Family & Phones" Tab**: 5th dashboard tab with built-in crisp vector QR code generator (`QRCoder`), live 5-minute invite countdown, copyable pairing links/codes, member roster, re-issue QR, and 1-click revocation.
- **Expanded Test Suite**: 450 automated tests passing across `LockService.Tests` (338), `LockController.Tests` (76), and `FocusLock.Companion.Tests` (36).

### Fixed
- Used `Microsoft Software Key Storage Provider` in `scripts/New-FocusLockLanCerts.ps1` to eliminate Windows 11 Smart Card prompts.
- Set `Mode=OneWay` on WPF `ProgressBar.Value` bindings and overrode `ControllerProfile.ToString()` in `LockController`.
- Updated `scripts/Set-FocusLockFirewall.ps1` to support `-FamilyPort` and always clean up/report the Family Portal firewall rule on `Disable` and `Status`.

## [1.0.0] - 2026-12-29

### Security & Hardening
- Fixed permanent self-DoS in `NonceStore` on cancelled requests or transient I/O errors, with in-memory rollback, unique `WriteThrough` temp files, retried atomic moves, and structured logging.
- Added bidirectional HMAC-SHA256 server response signing (`X-FocusLock-Response-Signature`) verified by `FocusLockApiClient` and the `/app` PWA to defeat local port-squatting spoofing.
- Added `CachingSecretStore` with DPAPI in-memory encryption, 30-second TTL, file-change tracking, and automatic invalidation on signature mismatch for seamless secret rotation.
- Added admin-only Windows Named Pipe local IPC (`\\.\pipe\FocusLockControl`) locked by `PipeSecurity` ACL to `SYSTEM`, `BUILTIN\Administrators`, and the running process owner.
- Added NTFS directory ACL hardening (`DirectoryAclGuard`) and startup validation for `StateDirectory`, `audit/`, and `Secrets/`.
- Added Kestrel connection/body/timeout limits, sliding-window protected endpoint rate limiting (120 req/min), and dual-ledger auth-failure burst throttling (20/s) to stop 401 log-flooding.
- Upgraded `FileSecurityAudit` to tamper-evident SHA-256 hash-chained JSONL (`security-audit.jsonl` + state-only `state-audit.jsonl`) with live verification (`GET /api/audit`).
- Added opt-in secure LAN mode with HTTPS (TLS 1.2/1.3) + mutual TLS (mTLS) client certificate validation enforcing Client Authentication EKU (`1.3.6.1.5.5.7.3.2`) plus SHA-1/SHA-256 thumbprint pinning (`TrustedClientCaPath` and/or `AllowedClientThumbprints`), private PKI provisioning (`scripts/New-FocusLockLanCerts.ps1`), and Private-network-only Windows Firewall automation (`scripts/Set-FocusLockFirewall.ps1`).

### Engine & Windows Enforcement
- Hardened `LockManager` startup re-disable rollback (`preserveOnFailure`), expiration status race handling, partial session logoff isolation, and background `Worker` crash resilience.
- Hardened `WindowsAccountManager` (`UF_LOCKOUT` detection & refusal on `NetUserSetInfo` level 1008 so independent password lockouts are never silently cleared, `WTSActive`-only quota tracking vs full session logoff, per-session WTS error isolation, session-ID reuse verification, domain controller rejection, and localized privileged-group checks for `Administrators`, `Backup Operators`, `Account Operators`, and `Server Operators`).
- Added configurable pre-logoff countdown grace warning via `WTSSendMessageW` (`Service:GracePeriodSeconds`, 0–600s) with `Immediate` override and graceful cancellation via `/api/unlock`.
- Replaced stub policy with a full bidirectional `CompositeRestrictionPolicy` engine: manual locks (1–720 min) + extensions (`POST /api/lock/extend`, up to 24h cap), DST-safe weekly time-of-day schedules (`GET/PUT /api/policies/schedule`, up to 28 windows with overnight wrap), daily active-session usage quotas (`GET/PUT /api/policies/quota`, 14-day history), and admin bonus time (`POST /api/policies/bonus`, 1–360 min).
- Added production Windows Service installer/uninstaller scripts (`scripts/Install-FocusLockService.ps1` staging into ACL-verified `%ProgramFiles%\FocusLock`, `scripts/Uninstall-FocusLockService.ps1` with stop-and-lease active-lock protection), SCM crash recovery, and Event Log integration.
- Hardened `scripts/Recover-TargetAccount.ps1` (full `appsettings.Local.json` & `-ServiceName` parity plus SHA-256 hash-chained `RecoveryCompleted` entries in both audit logs), `scripts/Set-SharedSecret.ps1`, and `scripts/Test-ReplayProtection.ps1`.

### UI, Web PWA & Engineering
- Redesigned `LockController` into a modern Dark/Light Fluent WPF dashboard with 4 tabs (`Overview & Control`, `Weekly Schedule`, `Daily Quota & Usage` with pure-WPF 14-day usage bar chart, and `Security Audit Log`), Multi-PC profile switcher (`LoopbackHttp`, `NamedPipe`, `LanMtls`), and System Tray support.
- Embedded a self-contained, installable Mobile Web PWA (`/app`, `/app/manifest.json`, `/app/sw.js`, `/app/icon.svg`) served directly by `LockService` with browser Web Crypto HMAC signing/verification, strict CSP headers, and `sessionStorage`-only secret handling.
- Added `LockController.Tests` (65 tests) alongside expanded `LockService.Tests` (286 tests) for a total of 351 automated tests.
- Added `FocusLock.sln`, `Directory.Build.props`, `.editorconfig`, Windows GitHub Actions CI (`.github/workflows/ci.yml`), issue/PR templates, `SECURITY.md`, `CONTRIBUTING.md`, `docs/ARCHITECTURE.md`, and `docs/DEPLOYMENT.md`.

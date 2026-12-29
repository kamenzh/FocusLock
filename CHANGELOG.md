# Changelog

All notable changes to FocusLock are documented in this file.

## [1.0.0] - 2026-12-29

### Security & Hardening
- Fixed permanent self-DoS in `NonceStore` on cancelled requests or transient I/O errors, with in-memory rollback, unique temp files, retries, and structured logging.
- Added HMAC-SHA256 server response signing (`X-FocusLock-Response-Signature`) verified by `FocusLockApiClient` to defeat local port-squatting spoofing.
- Added Windows Named Pipe local IPC (`\\.\pipe\FocusLockControl`) locked by NTFS/pipe ACL to `SYSTEM` and `BUILTIN\Administrators`.
- Added NTFS directory ACL enforcement for `StateDirectory`, `audit/`, and `Secrets/`.
- Added Kestrel connection/body limits, endpoint rate limiting, and separate/throttled auth-failure auditing to stop 401 log-flooding.
- Upgraded `FileSecurityAudit` to tamper-evident SHA-256 hash-chained JSONL with verification (`GET /api/audit`).
- Added opt-in secure LAN mode with HTTPS + mutual TLS (mTLS) client certificate verification and certificate provisioning script.

### Engine & Windows Enforcement
- Fixed `LockManager` startup re-disable rollback, expiration status race, partial session logoff handling, and worker crash isolation.
- Hardened `WindowsAccountManager` (`UF_LOCKOUT` masking, per-session WTS error isolation, privileged-group checks for `Backup Operators`/`Account Operators`/`Server Operators`).
- Added pre-logoff countdown grace warning via `WTSSendMessage` (configurable grace seconds + immediate lock override).
- Replaced stub policy with a full bidirectional composite restriction engine: manual locks + extensions (`POST /api/lock/extend`), weekly time-of-day schedules, daily interactive usage quotas, and admin bonus time.
- Added production Windows Service installer/uninstaller scripts (`Install-FocusLockService.ps1`, `Uninstall-FocusLockService.ps1`) and hardened `Recover-TargetAccount.ps1` and `Set-SharedSecret.ps1`.

### UI, Web PWA & Engineering
- Redesigned `LockController` into a modern dark/light Fluent WPF dashboard with Overview, Schedule Editor, Daily Quota & Usage chart, Audit Log viewer, Multi-PC profiles, and System Tray support.
- Added `LockController.Tests` with ViewModel and settings coverage.
- Embedded a responsive Mobile Web PWA (`/app`) served directly by `LockService`.
- Added `FocusLock.sln`, `Directory.Build.props`, `.editorconfig`, Windows GitHub Actions CI, and GitHub templates/docs.

# FocusLock Architecture & Security Deep Dive

This document describes the internal architecture, cryptographic protocol, Windows OS access controls, two-phase account ownership model, composite policy engine, and tamper-evident audit format of **FocusLock v1.0.0**.

---

## 1. System Overview & Concurrency Model

FocusLock is split into three production assemblies and two test suites in [`FocusLock.sln`](../FocusLock.sln):

| Project | Role |
| :--- | :--- |
| **`Shared`** | Public DTOs (`LockModels.cs`, `PolicyModels.cs`), canonical HMAC-SHA256 signing (`RequestSigning`), DPAPI & in-memory encrypted secret caching (`DpapiSecretStore`, `CachingSecretStore`), and `FocusLockApiClient` + `FocusLockTransport` (`LoopbackHttp`, `NamedPipe`, `LanMtls`). DTOs never hold key material. |
| **`LockService`** | ASP.NET Core Kestrel host + Windows Service (`Microsoft.Extensions.Hosting.WindowsServices`). Hosts the authenticated REST API, embedded Mobile Web PWA (`/app*`), 1-second policy reconciliation `Worker`, 15-second `NonceCleanupWorker`, `LockManager`, `WindowsAccountManager`, `WtsSessionNotifier`, atomic JSON stores, and hash-chained `FileSecurityAudit`. |
| **`LockController`** | Fluent WPF desktop dashboard supporting Dark/Light themes, 4 tabs (`Overview & Control`, `Weekly Schedule`, `Daily Quota & Usage`, `Security Audit Log`), multi-PC profiles (`ControllerSettings`), and System Tray integration (`TrayIconService`). |
| **`LockService.Tests`** | 286 deterministic tests covering HMAC/replay, DPAPI/audit hash chains, two-phase enforcement state machines, Win32 safety rules, Named Pipe/NTFS ACLs, composite policies, LAN mTLS EKU validation, PWA endpoints, and PowerShell scripts using fakes. |
| **`LockController.Tests`** | 65 automated tests covering `ControllerSettings` / profile validation, mTLS SHA-1/SHA-256 transport pinning, `MainViewModel`, sub-ViewModels (`Schedule`, `Quota`, `Audit`), and time formatting. |

### Single-Gate Concurrency & Exclusive State Lease

- **In-process serialization**: `LockManager` uses a single `SemaphoreSlim(1, 1)` gate to serialize startup initialization, API commands (`Lock`, `Extend`, `Unlock`, `UpdateSchedule`, `UpdateQuota`, `GrantBonus`), status reads, and the 1-second background `Worker.ReconcileAsync` loop. This eliminates races between expiration, early unlock, and OS account mutations.
- **Cross-process exclusion**: On startup, `StateDirectoryLease` acquires an exclusive `FileStream` (`FileShare.None`) on `<StateDirectory>\service.lock`, writes process diagnostics (`pid`, `startedUtc`, `machineName`), and holds it for the lifetime of the service. Both a second `LockService` instance and `scripts/Recover-TargetAccount.ps1` acquire this exact same lock file, guaranteeing that two writers/enforcers can never mutate the same state directory concurrently.

---

## 2. Threat Model & Trust Boundaries

| Threat | Defense in FocusLock |
| :--- | :--- |
| **Restricted Standard user sends API commands locally** | Protected `/api/*` endpoints require a 256-bit shared secret stored in an ACL-restricted directory (`SYSTEM` + `Administrators` + owner only) and DPAPI-encrypted. Furthermore, the Named Pipe (`\\.\pipe\FocusLockControl`) rejects non-admin connections at the Windows kernel ACL layer. |
| **Replay of captured authenticated HTTP request** | Every request includes a 256-bit random nonce and UTC Unix timestamp (±60s window). Valid nonces are hashed (SHA-256) and persisted in `nonce-cache.json` through `timestamp + 61s` (up to 121s), surviving service restarts. |
| **Local port-squatting / spoofed server response** | `AuthenticationMiddleware` signs every protected response with `X-FocusLock-Response-Signature`, binding the HTTP status code, the client's exact request nonce, and the response body SHA-256. Both `FocusLockApiClient` and `/app` reject unsigned or invalid responses. Named Pipe IPC removes TCP ports altogether for local admin control. |
| **Unauthorized LAN access or eavesdropping** | LAN access is disabled by default (`Lan:Enabled = false`). When enabled, plaintext HTTP is rejected; Kestrel enforces TLS 1.2/1.3 with **mutual TLS** client certificate validation (custom CA chain and/or SHA-1/SHA-256 thumbprint allowlist), and `Set-FocusLockFirewall.ps1` strictly permits only the Windows `Private` profile and `LocalSubnet`/explicit CIDR. |
| **Accidental lockout of an administrator or system account** | `AccountSafety.Validate` and `WindowsAccountManager` reject `BUILTIN\Administrators`, `Backup Operators`, `Account Operators`, `Server Operators`, RID < 1000, the configured `RecoveryAdminUsername`, the running service identity, domain controllers, and already-disabled accounts. |
| **Crash or power loss mid-disable** | Two-phase atomic persistence (`DisablePending` → OS disable + verify → `AccountDisabledByFocusLock`) ensures uncertain ownership is always detected on restart and routed to `RecoveryRequired` rather than silently abandoned. |
| **401 log-flooding to erase audit history** | Sliding-window rate limiting (120 req/min/client), auth-failure burst throttling (20 entries/sec with `Throttled:{count}` summaries), and a separate state-changing-only ledger (`state-audit.jsonl`). |

---

## 3. Cryptographic Protocol: Bidirectional HMAC-SHA256 & Replay Protection

Implemented in [`Shared/Security/RequestSigning.cs`](../Shared/Security/RequestSigning.cs), [`LockService/Security/AuthenticationMiddleware.cs`](../LockService/Security/AuthenticationMiddleware.cs), [`LockService/Security/RequestAuthenticator.cs`](../LockService/Security/RequestAuthenticator.cs), and [`LockService/Security/NonceStore.cs`](../LockService/Security/NonceStore.cs).

### 3.1 Request Headers & Canonical Wire Format

Every protected request must include exactly one value for each header, no query string, an unmodified raw request path matching ASP.NET Core's normalized path, and a body ≤ **4,096 bytes** (Kestrel enforces `MaxRequestBodySize = 5120`):

- `X-FocusLock-Timestamp`: canonical decimal UTC Unix seconds (no leading zeros, max 19 chars, within **±60 seconds** of server `IClock.UtcNow`).
- `X-FocusLock-Nonce`: 32 cryptographically random bytes encoded as **64 lowercase hexadecimal** characters.
- `X-FocusLock-Signature`: **44-character Base64** encoding of the 32-byte HMAC-SHA256 over the canonical request bytes.

The canonical request payload is **UTF-8 without BOM**, 6 lines joined by `\n` (LF), with **no trailing newline**:

```text
FocusLock-HMAC-SHA256-v1
<HTTP METHOD IN UPPERCASE>
<exact request path, e.g. /api/lock>
<X-FocusLock-Timestamp>
<X-FocusLock-Nonce>
<lowercase hex SHA-256 of the exact transmitted request body bytes>
```

For empty-body endpoints (`GET /api/status`, `POST /api/unlock`, `GET /api/policies/schedule`, `GET /api/policies/quota`, `GET /api/audit`), the body hash is the SHA-256 of 0 bytes (`e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855`), and `AuthenticationMiddleware` rejects any non-empty body with `400 Bad Request`.

Clients serialize the JSON payload once, sign those exact UTF-8 bytes, and transmit those exact bytes. On the server, `AuthenticationMiddleware` reads the raw stream into a bounded buffer before model binding and verifies the HMAC using `CryptographicOperations.FixedTimeEquals`.

### 3.2 Server Response Signing (Anti-Spoofing)

After executing an authenticated endpoint, `AuthenticationMiddleware` buffers the response into a `BoundedMemoryStream` (max **65,536 bytes**), computes `X-FocusLock-Response-Signature`, sets `Content-Length`, and writes the response.

The canonical response payload is **UTF-8 without BOM**, 4 lines joined by `\n`, with **no trailing newline**:

```text
FocusLock-HMAC-SHA256-Response-v1
<decimal HTTP status code, e.g. 200>
<exact X-FocusLock-Nonce from the request>
<lowercase hex SHA-256 of the exact response body bytes>
```

Binding the client's fresh per-request `X-FocusLock-Nonce` into the response HMAC guarantees:
1. Only a process possessing the genuine 256-bit shared secret could have produced the response.
2. An attacker squatting on `127.0.0.1:42831` cannot forge or replay an older server response to a new poll or command.

Both `FocusLockApiClient` (.NET) and the embedded Mobile Web PWA (`crypto.subtle.verify`) verify `X-FocusLock-Response-Signature` before parsing or trusting any response JSON (including 4xx/5xx API errors).

### 3.3 Secret Storage, Caching & Rotation

- **On-disk protection (`DpapiSecretStore`)**: Protects the 32-byte key with Windows DPAPI using application-specific entropy `FocusLock.SharedSecret.v1` and configurable `DataProtectionScope` (`CurrentUser` for dev/controller; `LocalMachine` for `LocalSystem` Windows Service). Caller buffers are always wiped with `CryptographicOperations.ZeroMemory` in `finally` blocks.
- **In-memory caching (`CachingSecretStore`)**: Caches the key for **30 seconds**, re-encrypted in memory with DPAPI (`CurrentUser`, entropy `FocusLock.SecretCache.v1`), while tracking the underlying file's `(Exists, LastWriteTimeUtc, Length)` stamp.
- **Zero-downtime rotation awareness**: If `RequestAuthenticator` encounters a signature mismatch against a cached key, it calls `CachingSecretStore.Invalidate()` and retries once against disk so rotated secret files take effect immediately.

### 3.4 Persistent Nonce Replay Cache (`NonceStore`)

```mermaid
flowchart TD
    REQ["Valid HMAC & Timestamp within +/-60s"] --> LOAD["Ensure nonce-cache.json loaded"]
    LOAD -->|Corrupt or I/O error| FAIL["Fail Closed (401 Authentication failed)"]
    LOAD --> PRUNE["Prune entries where expiresAt <= now"]
    PRUNE --> HASH["digest = SHA256(ASCII(nonce))"]
    HASH --> DUP{"digest in cache?"}
    DUP -->|Yes| REPLAY["401 ReplayRejected"]
    DUP -->|No| CAP{"entries.Count >= 4096?"}
    CAP -->|Yes| FULL["401 CacheFull"]
    CAP -->|No| ADD["Insert (digest, timestamp + 61s)"]
    ADD --> MUT{"Mutating request (non-GET)?"}
    MUT -->|Yes| PERSIST["Atomic WriteThrough Persist + Retry Move (25/50/100ms)"]
    PERSIST -->|Failure| ROLLBACK["Remove digest from memory (401 CacheUnavailable)"]
    PERSIST -->|Success| OK["Dispatch Endpoint"]
    MUT -->|No - GET| DIRTY["Mark dirty (flushed every 15s & on shutdown)"]
    DIRTY --> OK
```

Key properties of `NonceStore`:
- **Retention horizon**: `expiresAtUnixSeconds = requestTimestamp + 61` (up to 121 seconds for a request timestamped +60s in the future), ensuring a nonce cannot be replayed at any point while its timestamp remains valid.
- **Crash & cancellation resilience**: Mutating requests (`POST`, `PUT`) persist synchronously using a unique temp file (`nonce-cache.json.<guid>.tmp`, `FileOptions.WriteThrough` + `Flush(true)`) and retried `File.Move` (`25ms`, `50ms`, `100ms`). If persistence fails, the in-memory entry is rolled back so transient I/O errors cannot cause a permanent self-DoS.
- **Background pruning**: `NonceCleanupWorker` runs every **15 seconds** (and once during graceful shutdown) to prune expired digests and flush dirty read-only nonces.
- **Fail-closed semantics**: A corrupt `nonce-cache.json` (>1 MiB, invalid JSON, non-64-hex keys, >4,096 entries) causes all protected endpoints to fail closed with `401` while `/api/health` and timer expiration continue operating normally.

### 3.5 Kestrel Limits & Rate Limiting

Configured in [`LockService/Program.cs`](../LockService/Program.cs):
- `MaxConcurrentConnections = 100`
- `MaxRequestBodySize = 5120` (`RequestSigning.MaxBodyBytes + 1024`)
- `RequestHeadersTimeout = 10s`, `KeepAliveTimeout = 60s`
- `Kestrel:Endpoints` configuration sections are explicitly rejected at startup so listeners can only be configured through validated `Service:*` and `Lan:*` settings.
- Protected endpoints apply a sliding-window rate limiter (`ProtectedApi`): **120 requests / 1 minute** across **6 segments** (zero queue), partitioned by `RemoteIpAddress` (or `"named-pipe"` for IPC), returning `429 Too Many Requests` with `ApiResult`.

---

## 4. Transport & OS Access Control Architecture

### 4.1 Admin-Only Windows Named Pipe IPC (`NamedPipeAcl`)

When `Service:NamedPipeEnabled` is `true` (default), Kestrel listens on `\\.\pipe\<Service:NamedPipeName>` (default `FocusLockControl`). `NamedPipeAcl` creates a protected `PipeSecurity` DACL (`isProtected: true, preserveInheritance: false`) granting `PipeAccessRights.FullControl` **exclusively** to:
1. The current process user SID (useful when running locally in console mode)
2. `NT AUTHORITY\SYSTEM` (`S-1-5-18`)
3. `BUILTIN\Administrators` (`S-1-5-32-544`)

`UseNamedPipes` sets `CurrentUserOnly = false` and creates pipe instances via `NamedPipeServerStreamAcl.Create` so an elevated administrator running `LockController` can connect to a `LocalSystem` `LockService` while any Standard user receives `ACCESS_DENIED` directly from the Windows kernel.

### 4.2 Loopback HTTP

When `Service:HttpEnabled` is `true`, `ServiceSettings.Validate` strictly requires `Service:ListenAddress` to parse to `127.0.0.1` (`IPAddress.Loopback`). Loopback HTTP is protected by bidirectional HMAC signing + replay protection.

### 4.3 Opt-In LAN HTTPS + Mutual TLS (`LanKestrelConfigurator`)

Disabled by default (`Lan:Enabled = false`). When enabled:
1. **HTTPS mandatory**: `Lan:ServerCertificatePath` (`.pfx` with private key) is required; plaintext HTTP on a LAN interface is architecturally impossible.
2. **TLS versions**: Restricted to `Tls12 | Tls13`.
3. **Mutual TLS (`RequireClientCertificate = true` by default)**: Requires either `Lan:TrustedClientCaPath` or at least one valid SHA-1 (40 hex) / SHA-256 (64 hex) thumbprint in `Lan:AllowedClientThumbprints` (both may be configured together for defense-in-depth).
4. **Certificate validation (`ValidateClientCertificate`)**:
   - Rejects null or outside-validity-window (`NotBefore` / `NotAfter`) certificates.
   - If `AllowedClientThumbprints` is non-empty, requires a case-insensitive SHA-1 or SHA-256 match.
   - If `TrustedClientCaPath` is configured, builds an `X509Chain` with `X509ChainTrustMode.CustomRootTrust` anchored exclusively to the private FocusLock CA (`RevocationMode = NoCheck` for offline home LAN PKI).
5. **Firewall isolation**: `scripts/Set-FocusLockFirewall.ps1` creates rule `FocusLock-LAN-HTTPS-Private` strictly scoped to `-Profile Private` and rejects `Public`/`Any` profiles as well as overly broad remote addresses (`Any`, `*`, `0.0.0.0/0`, `::/0`, `Internet`).

### 4.4 NTFS Directory ACL Hardening (`DirectoryAclGuard`)

On startup, `StateDirectoryLease` calls `DirectoryAclGuard.EnsureRestrictedDirectory` on `StateDirectory` (which propagates via `ContainerInherit | ObjectInherit` to `audit/` and files within). `Set-SharedSecret.ps1` and `Install-FocusLockService.ps1` apply matching ACLs to `Secrets/`.

`DirectoryAclGuard.IsRestrictedToAdminsAndOwner` audits the effective DACL and flags any directory that grants `Allow` permissions to any forbidden broad SID:
- `Everyone` (`S-1-1-0`)
- `BUILTIN\Users` (`S-1-5-32-545`)
- `Authenticated Users` (`S-1-5-11`)
- `INTERACTIVE` (`S-1-5-4`)
- `NETWORK` (`S-1-5-2`)
- `ANONYMOUS LOGON` (`S-1-5-7`)
- `BUILTIN\Guests` (`S-1-5-32-546`)

Non-compliant directories emit a startup warning in `StartupDiagnostics` (logged to Console or Windows Event Log `Application` / source `FocusLock`).

---

## 5. Two-Phase Crash-Safe Account Ownership & Windows Enforcement

### 5.1 Target Safety Validation (`AccountSafety` & `WindowsAccountManager`)

Before inspecting or mutating any account, FocusLock enforces all of the following invariants:

1. **Local host only**: Rejects Domain Controllers (`NetServerGetInfo` level 101, server type mask `0x18`).
2. **Username format**: Unqualified local username, trimmed, ≤ 20 chars, no trailing `.`, no control or path/domain characters (`\/"[]:|<>+=;,?*@`).
3. **Local SAM account**: Resolved via `NetUserGetInfo` level 23 (`UF_NORMAL_ACCOUNT = 0x200`) and verified against `Environment.MachineName\TargetUsername`.
4. **Ordinary user SID**: Matches `^S-1-5-21-\d+-\d+-\d+-(\d+)$` with RID ≥ 1000.
5. **Privileged-group exclusion**: Translates well-known SIDs to localized Windows group names and enumerates **direct and indirect** local group membership via `NetUserGetLocalGroups(..., flags: 1)`, rejecting partial results (`read != total`) and refusing membership in:
   - `S-1-5-32-544` (`BUILTIN\Administrators` — required)
   - `S-1-5-32-551` (`BUILTIN\Backup Operators`)
   - `S-1-5-32-548` (`BUILTIN\Account Operators`)
   - `S-1-5-32-549` (`BUILTIN\Server Operators`)
6. **Self/Recovery protection**: Refuses `AccountEnforcement:RecoveryAdminUsername` and the current service process SID.
7. **Ownership precondition**: When locking, requires the target to currently be `Enabled = true`. FocusLock will never take ownership of an account already disabled by an administrator.

### 5.2 `state.json` Schemas & Atomic Persistence

`JsonLockStateStore` persists `<StateDirectory>\state.json` (max 64 KiB) via a unique temp file (`FileOptions.WriteThrough` + `Flush(flushToDisk: true)`) and retried `File.Move(..., overwrite: true)` (`25ms`, `50ms`, `100ms`):

- **Schema 1 (Timer-Only)**: `locked`, `lockUntilUtc`, optional `recoveryRequired`. Never carries enforcement metadata and can never implicitly escalate into real enforcement.
- **Schema 2 (Enforcement / DryRun)**: Must have `locked = true`, valid `targetUsername` & `targetSid`, and **exactly one** of `accountDisabledByFocusLock`, `disablePending`, or `simulatedEnforcement` set to `true`.

### 5.3 Two-Phase Lock & Logoff Sequence

```mermaid
sequenceDiagram
    participant Admin as Controller / Policy Worker
    participant LM as LockManager (Semaphore)
    participant Store as state.json (Atomic WriteThrough)
    participant WAM as WindowsAccountManager (SAM / WTS)
    participant Audit as FileSecurityAudit

    opt GracePeriodSeconds > 0 AND !Immediate AND Active Target Session
        LM->>WAM: WTSSendMessageW (MB_OK, MB_ICONWARNING, MB_TOPMOST)
        Note over LM: Wait until graceDeadlineUtc (cancellable via /api/unlock)
    end

    LM->>WAM: ValidateTarget (local, non-admin, RID>=1000, enabled)
    LM->>Store: Phase 1 - Save Schema 2 (DisablePending=true)
    LM->>WAM: NetUserSetInfo level 1008 (mask UF_LOCKOUT, set UF_ACCOUNTDISABLE)
    LM->>WAM: Re-read SAM and verify Enabled == false
    LM->>Audit: Record(AccountDisabled)
    LM->>Store: Phase 2 - Save Schema 2 (AccountDisabledByFocusLock=true, DisablePending=false)
    LM->>Audit: Record(LockAccepted, Enforced or PolicyRestriction)
    LM->>WAM: WTSEnumerateSessionsW, re-verify session SID, WTSLogoffSession(wait: false)
```

### 5.4 Failure Handling, Rollback & Startup Recovery

- **Disable fails in Phase 1**: FocusLock re-reads the SAM account. Only if the account is **positively verified still enabled** does it roll back to `LockState.Unlocked`. If the outcome is uncertain or rollback fails, it sets `RecoveryRequired = true` and blocks further enforcement.
- **Phase 2 persistence fails after disable**: `DisablePending = true` remains on disk, `RecoveryRequired` is triggered, and no sessions are logged off so the administrator can recover cleanly.
- **Partial session logoff failure**: Per-session WTS errors are isolated and aggregated; the verified ownership and expiration deadline remain active so the account is still restored when the timer expires.
- **Win32 flags safety**: `NetUserSetInfo` level 1008 masks out `UF_LOCKOUT` (`0x10`), because Windows rejects writing `UF_LOCKOUT` back via level 1008 even if the account previously had a bad-password lockout flag set.
- **Session ID reuse defense**: Immediately before `WTSLogoffSession` or `WTSSendMessageW`, `WindowsAccountManager` re-queries `WTSUserName` and `WTSDomainName` for that exact `sessionId` and verifies the resolved SID matches `expectedSid`.
- **Startup reconciliation (`InitializeAsync`)**:
  - Corrupt JSON or `RecoveryRequired = true` → blocks enforcement, keeps `/api/health` active.
  - Interrupted `DisablePending = true` → enters `RecoveryRequired` (ownership uncertain).
  - Enforced lock exists while config changed to `Enabled = false` or `DryRun = true` → enters `RecoveryRequired` without mutating the account.
  - Active owned lock whose target was manually re-enabled while service was down → transitions through `DisablePending` and re-disables with `preserveOnFailure: true`.
  - Expired owned lock on startup → validates configured target & recorded SID, calls `EnableTarget`, verifies `Enabled == true`, records `AccountEnabled` + `TimerExpired`, then clears `state.json`.

---

## 6. Composite Policy Engine & Bidirectional Reconciliation

Implemented in [`LockService/RestrictionPolicy.cs`](../LockService/RestrictionPolicy.cs), [`LockService/Policies/UsageTracker.cs`](../LockService/Policies/UsageTracker.cs), and [`LockService/Policies/JsonPolicyStore.cs`](../LockService/Policies/JsonPolicyStore.cs).

### 6.1 Policy Composition Rules

`CompositeRestrictionPolicy.EvaluateAll(manualState, utcNow)` evaluates three independent restriction sources:

1. **`ManualLock`**: Active while `state.Locked && state.LockUntilUtc > utcNow`. Supports `POST /api/lock` (1–720 min) and `POST /api/lock/extend` (1–720 additional min, capped at **1,440 min / 24h** total remaining).
2. **`ScheduledRestriction`**: Active whenever `utcNow` falls inside any merged restricted window in `SchedulePolicyConfig`.
3. **`DailyAllowance`**: Active whenever `DailyQuotaConfig.Enabled` is `true` and `usedSecondsToday >= (limitMinutesToday + bonusMinutesToday) * 60`, governing until the next local midnight in the quota's configured `TimeZoneId`.

**Governing decision**:
- If no source is active → `Restricted = false`.
- If any active source has `UntilUtc = null` (e.g., a continuous 7-day+ schedule block) → `Restricted = true, UntilUtc = null`.
- Otherwise → `Restricted = true` with the **latest** `UntilUtc` across all active sources, while reporting all active sources in `LockStatus.ActiveRestrictions`.
- **Early unlock safety**: `POST /api/unlock` evaluates `CompositeRestrictionPolicy` against `LockState.Unlocked`. If a schedule window or exhausted daily quota would still restrict the account, early unlock returns `409 Conflict` instead of creating an unlock/relock oscillation.

### 6.2 DST-Safe Weekly Schedule Evaluation (`SchedulePolicyEvaluator`)

- Up to **28** windows per config (`DayOfWeek`, 24-hour `HH:mm` `StartTime` and `EndTime`; equal start/end rejected).
- **Overnight windows**: When `EndTime < StartTime` (e.g., `21:30` → `07:00`), the window automatically spans into the next calendar day.
- **Continuous chain merging**: Expands windows across `dayOffset = -1..+8`, converts each boundary to UTC, sorts, and merges overlapping or adjacent intervals (`next.StartUtc <= current.EndUtc`).
- **DST transitions (`LocalToUtc`)**:
  - *Spring-forward invalid gap times*: snaps forward minute-by-minute to the exact valid post-transition instant.
  - *Fall-back ambiguous repeated times*: picks the **earlier** UTC instant for window start (`preferEarlier: true`) and the **later** UTC instant for window end (`preferEarlier: false`), ensuring restricted windows never shrink or drop an hour across DST changes.

### 6.3 Daily Active-Session Usage Quota (`UsageTracker`)

- Polled every **1 second** by `Worker` via `LockManager.ReconcileAsync`.
- Counts time **only** when `DailyQuota.Enabled` is `true`, the account is not locked, and `WindowsAccountManager` detects an active local interactive session (`SessionId > 0`) matching the validated target SID.
- **Sleep/hibernate safety**: Each tick's elapsed delta is clamped to `MaxTickDeltaSeconds = 60.0` so waking a sleeping PC never deducts hours of phantom usage.
- **Persistence (`policies.json`)**: Accumulates fractional seconds in memory and atomically flushes to `<StateDirectory>\policies.json` every **30 seconds**, on local midnight rollover, or immediately on any policy/bonus API update. Retains the latest **30 days** on disk (`MaxRetainedDays = 30`) and returns a **14-day** history window via `GET /api/policies/quota`.
- **Limits & Bonus**: Weekday and weekend limits range from **5 to 1,440 minutes**. Administrators can grant **1 to 360 minutes** per `POST /api/policies/bonus` call (cumulative daily cap 10,080 min); granting enough bonus time immediately reconciles and unlocks a quota-exhausted account.

---

## 7. Tamper-Evident Hash-Chained Audit Format

Implemented in [`LockService/Security/SecurityAudit.cs`](../LockService/Security/SecurityAudit.cs).

### 7.1 Dual Ledger Layout

Stored under `<StateDirectory>\audit\`:
- **`security-audit.jsonl`** (+ `security-audit.previous.jsonl`): All security events (`LockAccepted`, `UnlockAccepted`, `AuthenticationRejected`, `ReplayRejected`, `AccountDisabled`, `AccountEnabled`, `TimerExpired`).
- **`state-audit.jsonl`** (+ `state-audit.previous.jsonl`): Dedicated ledger containing **only** state-changing events (`LockAccepted`, `UnlockAccepted`, `AccountDisabled`, `AccountEnabled`, `TimerExpired`), immune to rotation pressure from unauthenticated traffic.

### 7.2 JSONL Entry Schema & Hash Chain

Each line is a compact JSON object terminated by `\n`:

```json
{"timestampUtc":"2026-12-29T15:00:00.0000000+00:00","event":"AccountDisabled","reasonCode":null,"sequence":42,"previousHash":"a1b2...","entryHash":"c3d4..."}
```

The `entryHash` is computed as lowercase hex SHA-256 over UTF-8 bytes of:

```text
{sequence}|{timestampUtc:O}|{event}|{reasonCode ?? ""}|{previousHash}
```

- Entry `sequence = 1` uses `GenesisHash` = 64 zeroes (`0000000000000000000000000000000000000000000000000000000000000000`).
- On startup, `FileSecurityAudit` resumes `(sequence, lastHash)` from the last valid line of the active file.
- Files rotate at **5 MiB** (`MaxFileBytes = 5 * 1024 * 1024`), moving the full file to `*.previous.jsonl` and resetting the new active file's chain to `GenesisHash`.
- **Auth-failure burst throttling**: At most **20** `AuthenticationRejected`/`ReplayRejected` entries are written per second. Excess failures within the same second are counted and emitted as a single chained `AuthenticationRejected` entry with `reasonCode: "Throttled:{count}"` on the next second or state-changing event.
- **Verification (`GET /api/audit`)**: Reads every line of `security-audit.jsonl`, verifies contiguous 1-based `sequence` numbers, `previousHash` linkage, and recomputed `entryHash`. Returns `{ chainValid, verifiedEntries, brokenAtIndex, entries }` (up to 100 newest entries).
- **Non-blocking fault tolerance**: Audit I/O failures log an error to the host logger but **never** block account restoration or expiration.

---

## 8. Embedded Mobile Web PWA Security Design

Implemented in [`LockService/WebApp/WebAppEndpoints.cs`](../LockService/WebApp/WebAppEndpoints.cs) and [`LockService/WebApp/WebAppAssets.cs`](../LockService/WebApp/WebAppAssets.cs).

- **Self-contained, zero external CDNs**: HTML, CSS, JavaScript, SVG icon, manifest, and service worker are embedded directly inside `LockService` and served at `/app`, `/app/manifest.json`, `/app/sw.js`, and `/app/icon.svg` (toggleable via `Lan:WebAppEnabled`).
- **Hardened HTTP response headers**:
  - `Content-Security-Policy: default-src 'self'; style-src 'unsafe-inline'; script-src 'unsafe-inline'; img-src 'self' data:; connect-src 'self'; frame-ancestors 'none'`
  - `X-Frame-Options: DENY`
  - `X-Content-Type-Options: nosniff`
  - `Referrer-Policy: no-referrer`
  - `Cache-Control: no-store` on `/app`
- **Service Worker isolation**: `/app/sw.js` caches only shell assets (`/app`, `/app/manifest.json`, `/app/icon.svg`) using network-first fallback and explicitly bypasses all `/api/*` and cross-origin requests.
- **Client-side Web Crypto**: Imports the 32-byte shared secret as a non-extractable `CryptoKey` (`HMAC`, `SHA-256`), generates 32-byte nonces via `crypto.getRandomValues`, signs every request matching `RequestSigning.CanonicalBytes` byte-for-byte, and verifies `X-FocusLock-Response-Signature` via `crypto.subtle.verify` before trusting any response.
- **Ephemeral secret storage**: The Base64 secret is stored only in `sessionStorage` (`focuslock_shared_key`), automatically cleared when the browser tab closes, and can be wiped immediately via **Lock / Clear Key**.

# Security Policy

## Safety Philosophy

FocusLock is designed to enforce timed access restrictions on a single configured **Standard (non-administrator) local Windows account** while maintaining strict operational guardrails:

- Never targets `BUILTIN\Administrators`, `Backup Operators`, `Account Operators`, `Server Operators`, built-in/system accounts (RID < 1000), the recovery administrator, or the running service identity.
- Never alters Safe Mode, Windows Recovery Environment (WinRE), BitLocker, UEFI/BIOS, or security software.
- Always keeps an offline, secret-independent administrator recovery path (`scripts/Recover-TargetAccount.ps1`).
- Never persists plaintext shared secrets in configuration or Git repositories.

## Supported Versions

| Version | Supported |
| --- | --- |
| `main` (v1.x / .NET 9) | Yes |

## Reporting a Vulnerability

Please **do not** open public issues for security vulnerabilities involving:
- Authentication bypass or HMAC/mTLS verification flaws
- Privilege escalation or local IPC/ACL bypass
- Account-safety bypasses (e.g., targeting an administrator or system account)
- Audit tampering or denial-of-service against expiration recovery

Instead, report vulnerabilities via [GitHub Security Advisories](https://github.com/kamenzh/FocusLock/security/advisories/new) with reproduction steps, affected component, and expected vs. actual behavior.

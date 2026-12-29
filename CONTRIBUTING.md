# Contributing to FocusLock

Thank you for your interest in contributing to FocusLock!

## Development Prerequisites

- Windows 10/11 (x64)
- [.NET 9 SDK](https://dotnet.microsoft.com/download/dotnet/9.0) (includes Windows Desktop runtime for WPF)
- PowerShell 5.1+ (64-bit)

## Getting Started

```powershell
dotnet restore FocusLock.sln
dotnet build FocusLock.sln
dotnet test FocusLock.sln
```

All automated tests use fake account managers and temporary directories — they **never** disable or modify real Windows accounts.

## Safety Rules for Pull Requests

1. **Never target real accounts in tests.** Always test enforcement through `IAccountManager` fakes.
2. **Never commit secrets or local machine configs.** Keep personal account names in gitignored `appsettings.Local.json` or environment variables.
3. **Preserve administrator recovery.** Every new restriction policy or state transition must remain recoverable via `scripts/Recover-TargetAccount.ps1`.
4. **Add tests for every bug fix and feature.** Security, concurrency, and persistence paths require deterministic tests using `IClock` and `ILockStateStore` abstractions.

## Code Style

- Follow `.editorconfig` (UTF-8, LF, file-scoped namespaces, nullable reference types enabled).
- Keep commits small, focused, and linked to an issue (`Fixes #N` / `Closes #N`).

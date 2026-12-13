# Contributing to OpenUninstall

Thank you for your interest in contributing to OpenUninstall!

## Prerequisites

- Windows 10 or Windows 11 (x64)
- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)
- [Node.js 22+](https://nodejs.org/)
- [pnpm 11+](https://pnpm.io/)
- *(Optional)* [NSIS 3](https://nsis.sourceforge.io/) (`makensis.exe`) to run the real NSIS end-to-end test suite (`node tools/test-e2e.mjs`)

## Development Workflow

```powershell
# 1. Build vendored BCU helpers, frontend, Host, and CLI
node tools/build.mjs

# 2. Run unit & security regression tests (Release x64)
dotnet test src/OpenUninstall.Tests/OpenUninstall.Tests.csproj -c Release -p:Platform=x64

# 3. Optional: run the 2-round real NSIS E2E test (sandboxed under %LOCALAPPDATA%\OpenUninstall\sandbox\e2e-v2)
node tools/test-e2e.mjs
```

For fast UI iteration against the live native backend:

```powershell
# Terminal 1: start Vite dev server
cd web
pnpm dev

# Terminal 2: launch Debug host pointed at loopback dev server
$env:OU_DEV_URL = "http://localhost:5173"
dotnet run --project src/OpenUninstall.Host/OpenUninstall.Host.csproj -c Debug -p:Platform=x64
```

## Coding & Safety Guidelines

1. **Fail-Closed by Default**: Any change touching deletion, path normalization, reparse-point resolution, registry backup/restore, or process launching must default to rejecting ambiguous or unreadable inputs and must include automated xUnit tests in `src/OpenUninstall.Tests/CoreEngineTests.cs`.
2. **Zero Warnings**: Keep C# builds (`Release | x64`) and TypeScript (`pnpm build` -> `tsc -b && vite build`) completely warning-free.
3. **Apache-2.0 Compliance for `third_party/bcu/`**:
   - Prefer keeping new logic inside `src/OpenUninstall.*`.
   - If you must modify a file under `third_party/bcu/`, add a prominent modification notice header at the top of that file and summarize the change in root `NOTICE` (per Apache License 2.0 Section 4(b)).
4. **Keep Commits Clean**: Never commit personal paths, local signing certificate thumbprints, `dist/`, `out/`, or local user screenshots.

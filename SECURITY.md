# Security Policy

OpenUninstall performs privileged file-system, registry, and process operations on Windows. Safety and recoverability are treated as first-class correctness requirements.

## Security Architecture Highlights

- **Fail-Closed `SafetyGate`**: Permanently blocks deletion of Windows core directories, boot/EFI files, `.sys` kernel drivers (and directories containing them or unreadable subdirectories), Windows services (`ServiceEntry`), MSI Installer databases, COM `Interface`/`ShellEx`/`PersistentHandler`, executable association subtrees (`exefile`, `.exe`, `lnkfile`, `batfile`, etc.), Explorer shell menu containers, shared top-level vendor registry roots, cross-account user profile containers (`C:\Users\*`, `HKEY_USERS\<SID>`), device/UNC/ADS paths, and unresolvable or circular NTFS reparse points (`Volume{GUID}`, `GLOBALROOT`, >260-char ancestor junctions).
- **Non-Destructive Recovery**:
  - Pre-uninstall registry keys are snapshotted losslessly (`.regbak.json`, Fail-Closed on unsupported types or access errors) before invoking uninstallers.
  - Residue files and registry entries are moved/backed up into isolated timestamped batches (`manifest.json`) with conflict checks that refuse to overwrite newly created files on restore.
  - Same-volume locked files fail atomically without falling back to partial copy-and-delete.
- **Process & WebView2 Isolation**:
  - `SimpleDelete` and destructive `cmd.exe`/`powershell.exe` uninstall commands are intercepted and routed through `SafetyGate` + rollback trash.
  - Release builds restrict `OU_DEV_URL` to loopback origins, enforce `NavigationStarting` & `FrameNavigationStarting` origin allowlists, disable host objects, and validate WebView2 RPC origins.
- **Zero Telemetry**: OpenUninstall makes no outbound network requests and collects no user analytics.

## Known Residual Boundaries

- **Third-Party Official Uninstallers**: When OpenUninstall launches a vendor's own official uninstaller executable (MSI, NSIS, Inno, Store, etc.), the internal actions performed by that vendor executable are governed by the vendor installer itself.
- **Bounded `.sys` Scan Budget**: `SafetyGate.DirectoryContainsKernelDriver` enforces a bounded budget (`100,000` files / `1.5s`) to keep UI responsiveness intact on massive directories.
- **Windows Symbolic Links vs. Junctions**: Automated CI and non-elevated tests exercise real NTFS junctions (`mklink /J`); elevated testing is recommended when modifying reparse-point logic.

## Reporting a Vulnerability

If you discover a `SafetyGate` bypass, registry corruption vector, rollback data-loss bug, or command-injection issue:

1. **Please do not open a public issue with exploit details for unpatched critical bugs.**
2. Use GitHub's **Private Vulnerability Reporting** ("Security" tab -> "Report a vulnerability") on this repository, or contact the maintainer with:
   - Affected file/component and exact reproduction steps
   - Windows version & elevation context (standard user vs. Administrator)
   - Expected vs. actual behavior and impact assessment

Confirmed P0/P1 safety issues will be prioritized with regression tests added to `src/OpenUninstall.Tests/CoreEngineTests.cs`.

# BackThread Release Process

> **Current Release Status:** `0` tagged GitHub Releases have been published yet. All builds and artifacts remain pre-release (`0.2.0` development stream) and are verified via `.github/workflows/ci.yml`.

## Release Artifacts & Packaging Routes

### 1. Windows Self-Contained Bundle (`artifacts/release/Windows`)

Two entrypoints stage portable `win-x64` Windows deliverables cleanly:

- **PowerShell route (`scripts/build.ps1 -Publish`)**: Builds `BackThread.sln` (`Release`), publishes `BackThread.Host`, `BackThread.Tray`, `BackThread.Simulator`, and `BackThread.DeviceTests` self-contained for `win-x64`, copies `config/example.json`, `LICENSE`, `THIRD_PARTY_NOTICES.md`, `extensions/chromium/`, `packaging/msix/`, third-party `licenses/`, and generates `checksums.sha256`.
- **Python release stager (`scripts/publish-windows-release.py`)**: Enforces strict filename exclusion (`session.key`, `local.json`, `*.secret`, `*.key`, `spotify.token*`) so no local keys or DPAPI tokens enter portable artifacts before writing `checksums.sha256`.
- **Desktop WinUI App (`BackThread.Desktop.sln`)**: Built with `dotnet build BackThread.Desktop.sln -c Release -p:Platform=x64`, including `BackThread.Daemon` and `BackThread.App` (consuming `NativeShellKit` `0.2.0-alpha.4`).

### 2. Optional Windows MSIX Package (`packaging/msix/`)

To enable Windows 10/11 Action Center notification mirroring via `UserNotificationListener` package identity, package the published Windows folder using [`packaging/msix/Build-Msix.ps1`](../packaging/msix/Build-Msix.ps1) with Windows 10/11 SDK (`MakeAppx.exe`) and a user-supplied signing certificate (`-CertPfxPath`). BackThread never installs self-trusted root certificates automatically.

### 3. iOS Build Profiles (`BackThread-iOS15.ipa` / `BackThread.ipa`)

- **CI `macos-ios` job ([`.github/workflows/ci.yml`](../.github/workflows/ci.yml))**: Compiles `bt_wire.c`, `BTPcmRing.c`, `BTAgent` + UIKit sources with `xcrun -sdk iphoneos clang -arch arm64 -miphoneos-version-min=15.0 -Werror`, verifies Mach-O integrity, and uploads `BackThread-iOS15.ipa`.
- **Cross-compile `scripts/build-ios.py`**: Supports deterministic ARM64 builds (`SOURCE_DATE_EPOCH=0`) for `ios12-universal` (minimum iOS 12.0, SDK 12.4) or `ios15` using externally supplied Zig `0.13.0`, LLVM LLD `23.1.5`, Apple SDK headers, and `rcodesign`.

## Pre-Release Verification Checklist

1. **Automated 3-OS CI passes**:
   - `linux-core`: `BackThread.Tests`, `BackThread.Daemon.dll --smoke-test`, `gcc` ASan/UBSan + `clang` C11 core tests, `python3` unittest suite.
   - `windows-desktop`: `BackThread.Desktop.sln` (`Release | x64`), `BackThread.Tests`, `BackThread.Daemon.exe --smoke-test`.
   - `macos-ios`: `BackThread-iOS15.ipa` + `BackThread.Agent` compilation & Mach-O validation.
2. **Secret-leak verification**: Ensure `session.key`, `local.json`, `*.secret`, `*.key`, and Spotify DPAPI tokens are absent from staged archives (`checksums.sha256`).
3. **Physical Hardware Gate**: Before tagging a GA or hardware-certified release, execute [`NEXT_STEPS.md`](NEXT_STEPS.md) on a real Windows desktop and USB/Wi-Fi connected iPhone.

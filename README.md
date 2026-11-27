<p align="center"><img src="docs/images/icon.svg" width="72" alt="BackThread icon"></p>

<h1 align="center">BackThread</h1>

<p align="center">
  <b>English</b> ·
  <a href="docs/README.vi.md">Tiếng Việt</a>
</p>

<p align="center"><b>Turn an old iPhone in your drawer into a second screen and wireless speaker for your Windows PC.</b><br>
Stream PC sound, control music, view desktop alerts and tap quick actions over USB or Wi-Fi.<br>
Windows 10/11 and iOS 12–18. No account, no cloud service and no .NET install required.</p>

<p align="center">
  <a href="https://github.com/trungduc22/BackThread/releases"><b>Download</b></a> ·
  <a href="#quick-start"><b>Quick start</b></a> ·
  <a href="#what-you-can-do"><b>What you can do</b></a>
</p>

<p align="center">
  <a href="https://github.com/trungduc22/BackThread/actions/workflows/ci.yml"><img src="https://github.com/trungduc22/BackThread/actions/workflows/ci.yml/badge.svg" alt="CI"></a>
  <a href="https://github.com/trungduc22/BackThread/releases"><img src="https://img.shields.io/github/v/release/trungduc22/BackThread?include_prereleases&label=release&style=flat-square" alt="Release"></a>
  <img src="https://img.shields.io/badge/Windows%2010%2F11-Native%20AOT-0078D4?style=flat-square" alt="Windows 10/11 Native AOT">
  <img src="https://img.shields.io/badge/iOS-12%E2%80%9318%20ARM64-333333?style=flat-square" alt="iOS 12 to 18 ARM64">
  <a href="LICENSE"><img src="https://img.shields.io/badge/license-MIT-blue?style=flat-square" alt="MIT license"></a>
</p>

<p align="center"><img src="docs/images/hero-v2-dark.png" width="860" alt="BackThread Calm Mica Dark Dashboard"><br>
<sub>Interface preview with sample data (Calm Mica dark mode &amp; light mode below).</sub></p>

| Light Theme | Modules &amp; Device Settings |
| :---: | :---: |
| ![BackThread Light Theme](docs/images/hero-v2-light.png) | ![BackThread Modules](docs/images/modules-v2-dark.png) |

**BackThread** pairs a lightweight Windows app with an old iPhone on your desk. Listen to computer audio through the phone, control playback from across the room, hand off video playback, or keep quick shortcuts within thumb reach — while your files and audio stay on your own network.

---

## What you can do

| Use it for | What it gives you |
|---|---|
| **PC sound on iPhone** | Switch between **PC Only**, **Phone Only**, or **Both**, and balance audio across multiple Windows PCs |
| **Music &amp; video controls** | Ambient Now Playing card, play/pause/skip controls, and independent video playback handoff |
| **Desktop notifications** | Mirror important alerts to a clean top bar on the phone — plus feed live previews to **OmniInbox** |
| **Desk touch deck** | Tap customizable buttons and quick shortcuts for apps, scripts, and daily tools |
| **Multi-PC ready** | Connect up to 3 Windows PCs cleanly with isolated mixer channels and automatic lease handling |
| **Private &amp; local** | Talks directly over your Apple USB cable or encrypted local Wi-Fi with QR pairing — zero cloud servers |

---

## Quick start

You need a **Windows 10 or 11 PC** and an **iPhone running iOS 12–18** (such as an old iPhone 6). Release builds do not require installing `.NET`.

### 1. Open BackThread on Windows

- Download the Windows package from [**Releases**](https://github.com/trungduc22/BackThread/releases) (`BackThread-Setup-x64.exe` or the portable `.zip` — or extract the latest V2 Native AOT Portable build).
- Open **`BackThread.App.exe`**. The lightweight background service (`BackThread.Daemon.exe`) runs quietly in the tray and closes dashboard memory down when you close the window.

### 2. Connect your iPhone

| USB cable (plug &amp; go) | Wi-Fi (wireless via QR code) |
|---|---|
| Install the matching iOS `.ipa`, `.tipa`, or `.deb` from [**Releases**](https://github.com/trungduc22/BackThread/releases) onto your iPhone. | Install the iOS app, then make sure your iPhone and PC are on the same Wi-Fi network. |
| Plug in a standard Apple USB cable, trust the computer on your iPhone, and BackThread connects automatically. | Open **Devices** in BackThread on Windows, click **Pair over Wi-Fi**, and scan the QR code from your iPhone. |

### 3. Pick an audio mode &amp; enjoy

Open BackThread from the taskbar or system tray, choose **Phone Only** or **Both** for audio output, and play anything on your PC. Sound routes straight to your iPhone speaker or headphones.

---

<details>
<summary><b>For developers (build from source, Native AOT &amp; docs)</b></summary>

BackThread V2 is built with **.NET 10 Native AOT**, **WinUI 3 (Windows App SDK 2.7.0)**, **NativeShellKit 1.1.1**, and an **Objective-C / C11** iOS client (`69/69` automated desktop/protocol tests pass headless; live Win10 &amp; physical iPhone 6 hardware checks are tracked separately).

```powershell
# Verify offline SDK feed, restore locked packages & run headless tests
dotnet build BackThread.Desktop.sln -c Release -p:Platform=x64
dotnet run --no-build --project tests/BackThread.Tests/BackThread.Tests.csproj -c Release

# Run the isolated Native AOT Daemon smoke test and pre-COM App self-test
.\BackThread.Daemon.exe --smoke-test --require-native-aot --isolated
.\BackThread.App.exe --self-test --require-native-aot
```

- [docs/BUILD_WINDOWS.md](docs/BUILD_WINDOWS.md) &amp; [docs/BUILD_IOS.md](docs/BUILD_IOS.md) — Windows Native AOT publish &amp; iOS `.ipa`/`.tipa`/`.deb` builds
- [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) — 7-channel `BTH1` wire protocol, WASAPI rings &amp; External PiP
- [docs/SECURITY.md](docs/SECURITY.md) — HMAC-SHA256 Pipe IPC v2, QR certificate pinning &amp; DPAPI tokens
- [CHANGELOG.md](CHANGELOG.md) — Full branch &amp; version history

</details>

---

## Part of the Lopitan Native Suite

| App | What it does |
|---|---|
| **BackThread** | Turn an old iPhone into a Windows wireless speaker, media screen &amp; touch deck *(this repo)* |
| [**OmniInbox**](https://github.com/trungduc22/OmniInbox) | Calm unified inbox for IMAP mail previews, Windows alerts &amp; BackThread notifications |
| [**DailyOps**](https://github.com/trungduc22/DailyOps) | Lightweight calendar, subscription trial guard &amp; zero-daemon Windows automation |
| [**HiberDesk**](https://github.com/trungduc22/HiberDesk) | Save &amp; restore browser tabs, clean folders safely &amp; sync between two PCs |
| [**GhostCode**](https://github.com/trungduc22/GhostCode) | Auto-snapshot C/C++/Python code saves with diff viewer &amp; built-in test runner |
| [**NativeShellKit**](https://github.com/trungduc22/NativeShellKit) &amp; [**LopitanCore**](https://github.com/trungduc22/LopitanCore) | Shared Calm Mica WinUI 3 shell SDK &amp; cross-app task/IPC engine powering the suite |

Licensed under the [MIT License](LICENSE).

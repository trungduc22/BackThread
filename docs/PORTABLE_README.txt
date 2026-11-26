BackThread 0.2.0 — Windows x64 Self-Contained Portable Package

Self-contained Windows executables and optional legacy tools. Chromium
Native Messaging extension, and optional MSIX manifest are included. Keep DLLs,
runtime configuration, and notices together. No .NET SDK/runtime install is
needed to run these executables. No session key, OAuth client secret, or private
token is shipped.

1. Quick start (Windows 10/11 x64 — no .NET SDK required)
   Double-click BackThread.Daemon.exe (tray icon + IPC), then BackThread.App.exe
   (or click "Open Dashboard" in the tray menu) to launch the Spotify-TV Media
   dashboard and 3-bar hamburger (☰) menu.

   Optional CLI / manual USB key setup:
   Open PowerShell in this directory and run:
     powershell -File Setup-Portable.ps1 -Transport usb
   (or -Transport localhost for simulator testing without an iPhone).
   Keep config/session.key private and provision the 64-hex key onto the
   BackThread iOS app under Setup -> Pair (or pair over Wi-Fi QR in Devices & Pairing).

2. Headless daemon and legacy tools
   The Native AOT daemon uses authenticated Protocol v2 Named Pipe IPC with
   the Dashboard. Launch the daemon with --config "<absolute config path>"
   for an existing portable profile. Some developer bundles stage the daemon
   under daemon/ and include the legacy Host for HTTP integrations and tests.
   Exit any other BackThread coordinator before starting a different version.

3. Physical USB acceptance & simulator
   BackThread.DeviceTests.exe --key-file config/session.key
   BackThread.DeviceTests.exe --key-file config/session.key --fixture --seconds 3 --worker
   BackThread.Simulator.exe --key-file config/session.key
   BackThread.Host.exe --diagnose | --audio-probe | --media-self-test

4. Verification & trust boundaries
   - The legacy Host tools use the loopback HTTP API with Bearer session-key auth.
   - Direct HTTPS media streams (MP4/HLS/audio) and Mode B buffered USB transfer
     handoff are supported over USB control + Wi-Fi or Mode B chunks; YouTube
     extraction or cipher decoding is intentionally NOT performed (compliant
     oEmbed metadata + Windows Mode D control + Live PCM / opt-in embed only).
   - Verify bundle integrity with checksums.sha256 before running on Windows.
   - Linux cross-builds and simulator soak checks do not substitute for physical
     Windows GUI, speaker listening, and iPhone 6 acceptance tests.

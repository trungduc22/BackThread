# Gate G3 on physical Windows 10

Use the i7-5500U laptop at 1366 × 768 and 96 DPI. Run this kit and the NativeShellKit T2-04 kit in the same verification session. Run each harness separately so there is no overlap with the idle measurements.

## Verify the BackThread daemon

Extract the ZIP into a fresh folder and open 64-bit Windows PowerShell 5.1 there. Compare the ZIP SHA-256 with the checksum in the Architect report. Confirm each file against `SHA256SUMS` before starting.

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\verify-daemon-aot.ps1 -Publish .\daemon -Output .\results -SoakSeconds 120
```

The harness starts headless instances with an isolated data directory. It collects one first launch, five warm launches, a 60-second idle window, the signed IPC smoke test and a local loopback soak. The audio probe plays a quiet tone through the Windows default rendering device. Keep the output active and use the laptop normally only after the harness finishes. Keep `results` even if the harness exits with an error.

## Run the physical iPhone 6 acceptance

1. Record the Windows build, iPhone model, iOS version and BackThread iOS build. Use the existing iOS 12.5.8 app and the existing BackThread Windows identity and configuration. If you need a config outside the default location, launch `daemon\BackThread.Daemon.exe --config "<absolute existing local.json path>"`. Close other BackThread coordinators before launching.
2. Use the matching Protocol v2 dashboard for pairing and route selection. This daemon kit supports saved profiles on its own. For a new QR pairing, build BackThread.App from the same commit and set BACKTHREAD_DAEMON_PATH to the extracted daemon executable before starting the dashboard. For USB, confirm the Apple Mobile Device Service is running and the trusted iPhone is reachable. Confirm the saved USB pairing still authenticates. For LAN, confirm an existing trusted device reconnects and repeat a fresh QR pairing if an isolated test device is available.
3. Stream a known audio source to the physical iPhone for 60 minutes. Record the active route, audible dropouts, recovery time after disconnect/reconnect, and daemon private bytes and handle count at the start and every five minutes. Switch the default render endpoint during the run if a second one is available. Confirm audio resumes and record which endpoint was used.
4. Archive the BackThread `results` folder, physical-device observations and the separate NativeShellKit T2-04 results for Architect review. Keep session keys, tokens, certificates, full user configs and personal data out of the evidence.

## Roll back the daemon

Exit the native daemon and start the previous dashboard and daemon from the previous distribution together. Keep both builds in separate directories. The iPhone connection still uses BTH1 and the existing session key and registry. The desktop v2 app and old v1 daemon require matching client/server versions.

using System.Text.Json;
using BackThread.Host;
using BackThread.Host.StreamDeck;
using BackThread.Transport;

namespace BackThread.Tests;

internal static class DeviceRemovalAndDeckTests
{
    public static async Task RunAllAsync(Func<string, Func<Task>, Task> test)
    {
        await test("devices.remove-preserves-tombstone-blocks-reconnect-and-allows-fresh-pairing", () =>
        {
            string dir = Path.Combine(Path.GetTempPath(), "bt-dev-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                string path = Path.Combine(dir, "devices.json");
                var reg = new DeviceRegistry(path);
                reg.AuthorizePairing("iphone-real", "Duc iPhone", "WifiLan");
                reg.AuthorizePairing("iphone-other", "Other iPhone", "Usb");
                reg.AuthorizePairing("simulator", "Simulated iPhone 15", "Localhost");

                // Revoke and remove simulator + real device
                Check.True(reg.Revoke("simulator"));
                Check.True(reg.Remove("simulator"));
                Check.True(reg.Remove("iphone-real"));

                // Visible list should ONLY contain iphone-other
                var visible = reg.List();
                Check.Equal(1, visible.Count);
                Check.Equal("iphone-other", visible[0].DeviceId);

                // Both removed devices must remain revoked (tombstoned)
                Check.True(reg.IsRevoked("simulator"));
                Check.True(reg.IsRevoked("iphone-real"));
                Check.True(!reg.IsRevoked("iphone-other"));

                // Restart daemon (reload from disk) and verify persistence
                var reloaded = new DeviceRegistry(path);
                Check.Equal(1, reloaded.List().Count);
                Check.True(reloaded.IsRevoked("simulator"));
                Check.True(reloaded.IsRevoked("iphone-real"));

                // Ordinary RecordSeen / UpdateFromHello MUST NOT restore trust or un-revoke
                reloaded.RecordSeen("iphone-real", "Duc iPhone", "WifiLan");
                using var helloDoc = JsonDocument.Parse("{\"deviceName\":\"Duc iPhone\",\"iosVersion\":\"17.0\"}");
                reloaded.UpdateFromHello("iphone-real", "Duc iPhone", TransportRouteKind.WifiLan, helloDoc.RootElement);
                Check.True(reloaded.IsRevoked("iphone-real"));
                Check.Equal(1, reloaded.List().Count);

                // Fresh authenticated pairing MUST clear tombstone and restore device
                reloaded.AuthorizePairing("iphone-real", "Duc iPhone", "WifiLan");
                Check.True(!reloaded.IsRevoked("iphone-real"));
                Check.Equal(2, reloaded.List().Count);
            }
            finally
            {
                try { Directory.Delete(dir, true); } catch { }
            }
            return Task.CompletedTask;
        });

        await test("streamdeck.profiles-pages-tiles-persistence-remote-sanitization-and-safety", async () =>
        {
            string dir = Path.Combine(Path.GetTempPath(), "bt-deck-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                string deckPath = Path.Combine(dir, "stream-deck.json");
                string keyPath = Path.Combine(dir, "session.key");
                Authentication.CreateKey(keyPath);

                var svc = new StreamDeckService(deckPath);
                var initial = svc.GetConfig();
                Check.True(initial.Profiles.Count >= 3);

                // Add custom profile with multiple pages and a local-app tile
                var customProfile = new StreamDeckProfile
                {
                    Id = "study",
                    Name = "Study",
                    Columns = 3,
                    Rows = 3,
                    Pages =
                    [
                        new StreamDeckPage
                        {
                            Id = "p1",
                            Title = "Main",
                            Tiles =
                            [
                                new StreamDeckTile { Id = "t-status", Row = 0, Column = 0, Title = "Status", ActionType = "status.show" },
                                new StreamDeckTile { Id = "t-page", Row = 0, Column = 1, Title = "Open Audio", ActionType = "app.open.page", Parameters = new() { ["page"] = "audio" } },
                                new StreamDeckTile { Id = "t-badurl", Row = 0, Column = 2, Title = "Bad URL", ActionType = "win.open.url", Parameters = new() { ["url"] = "file:///C:/Windows/win.ini" } },
                                new StreamDeckTile { Id = "t-app", Row = 1, Column = 0, Title = "Secret App", ActionType = "win.launch.app", Parameters = new() { ["path"] = @"C:\Secret\MyTool.exe" } },
                                new StreamDeckTile { Id = "t-dev", Row = 1, Column = 1, Title = "Phone Status", ActionType = "device.status" }
                            ]
                        },
                        new StreamDeckPage { Id = "p2", Title = "Page 2", Tiles = [] }
                    ]
                };
                var updated = initial with { ActiveProfileId = "study", Profiles = [.. initial.Profiles, customProfile] };
                svc.SaveConfig(updated);

                // Reload persistence check
                var reloaded = new StreamDeckService(deckPath);
                Check.Equal("study", reloaded.GetConfig().ActiveProfileId);
                Check.Equal(2, reloaded.GetConfig().Profiles.First(p => p.Id == "study").Pages.Count);

                // Remote snapshot must strip local Windows paths and mark RequiresConnectedDevice unavailable when offline
                var remoteOffline = reloaded.BuildRemoteSnapshot(deviceConnected: false);
                string remoteJson = JsonSerializer.Serialize(remoteOffline);
                Check.True(!remoteJson.Contains("MyTool.exe", StringComparison.OrdinalIgnoreCase));
                var devTile = remoteOffline.Pages[0].Tiles.First(t => t.Id == "t-dev");
                Check.True(!devTile.Available);

                // Execution safety checks against real HostRuntime
                using var runtime = new HostRuntime(new HostConfig
                {
                    KeyFile = keyPath,
                    Transport = "localhost",
                    EnableHttpApi = false,
                    StreamAudio = false,
                    Lan = new LanConfig { Enabled = false, DeviceRegistryPath = Path.Combine(dir, "devices.json") }
                }, dataDirectory: dir);
                string? openedPage = null;
                var statusRes = await reloaded.ExecuteTileAsync("t-status", runtime, p => openedPage = p);
                Check.True(statusRes.Success);

                var pageRes = await reloaded.ExecuteTileAsync("t-page", runtime, p => openedPage = p);
                Check.True(pageRes.Success);
                Check.Equal("audio", openedPage ?? "");

                // file:// URL must be rejected
                var badUrlRes = await reloaded.ExecuteTileAsync("t-badurl", runtime);
                Check.True(!badUrlRes.Success);

                // Offline device action must fail cleanly
                var devRes = await reloaded.ExecuteTileAsync("t-dev", runtime);
                Check.True(!devRes.Success);
            }
            finally
            {
                try { Directory.Delete(dir, true); } catch { }
            }
        });
    }
}

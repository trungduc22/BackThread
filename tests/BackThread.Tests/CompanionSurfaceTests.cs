using System.Buffers.Binary;
using System.Net;
using System.Text;
using System.Text.Json;
using BackThread.Host.Companion;

namespace BackThread.Tests;

internal static class CompanionSurfaceTests
{
    public static async Task RunAllAsync(Func<string, Func<Task>, Task> test, string root, CancellationToken ct)
    {
        await test("stage5.baseline-jpeg-and-portal-wire", () =>
        {
            byte[] bgra = new byte[64 * 48 * 4];
            for (int y = 0; y < 48; y++)
            {
                for (int x = 0; x < 64; x++)
                {
                    int p = (y * 64 + x) * 4;
                    bgra[p + 0] = (byte)(x * 4);
                    bgra[p + 1] = (byte)(y * 5);
                    bgra[p + 2] = 180;
                    bgra[p + 3] = 255;
                }
            }

            byte[] jpeg = BaselineJpegEncoder.EncodeBgra32(bgra, 64, 48, 64 * 4, quality: 72);
            Check.True(jpeg.Length > 100);
            // Valid JPEG SOI (FF D8) and EOI (FF D9)
            Check.Equal((byte)0xFF, jpeg[0]);
            Check.Equal((byte)0xD8, jpeg[1]);
            Check.Equal((byte)0xFF, jpeg[^2]);
            Check.Equal((byte)0xD9, jpeg[^1]);

            byte[] pkt = Win32WindowPortalCapture.BuildPortalPacket(portalId: 2, width: 64, height: 48, flags: 3, seq: 99, jpeg);
            Check.Equal((byte)'B', pkt[0]);
            Check.Equal((byte)'T', pkt[1]);
            Check.Equal((byte)'P', pkt[2]);
            Check.Equal((byte)'1', pkt[3]);
            Check.Equal((ushort)2, BinaryPrimitives.ReadUInt16BigEndian(pkt.AsSpan(4, 2)));
            Check.Equal((ushort)64, BinaryPrimitives.ReadUInt16BigEndian(pkt.AsSpan(6, 2)));
            Check.Equal((ushort)48, BinaryPrimitives.ReadUInt16BigEndian(pkt.AsSpan(8, 2)));
            Check.Equal((uint)99, BinaryPrimitives.ReadUInt32BigEndian(pkt.AsSpan(12, 4)));
            return Task.CompletedTask;
        });

        await test("stage5.local-surface-api-token-push-and-events-roundtrip", async () =>
        {
            string dir = Path.Combine(root, "companion-api");
            await using var server = new LocalSurfaceApiServer(dir, preferredPort: 0);
            CompanionSurfaceDocument? receivedDoc = null;
            server.OnSurfacePushedAsync = (doc, _) =>
            {
                receivedDoc = doc;
                return Task.CompletedTask;
            };
            server.Start();
            Check.True(server.Port > 0);
            string token = server.ReadTokenForOwner();
            Check.True(token.Length >= 32);

            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{server.Port}") };

            // 1. Unauthenticated /v1/health succeeds
            using var healthResp = await http.GetAsync("/v1/health", ct);
            Check.Equal(HttpStatusCode.OK, healthResp.StatusCode);

            // 2. Unauthenticated /v1/surface/push is rejected with 401
            string mcJson = """
                {
                  "profileId": "minecraft",
                  "title": "Minecraft Dual-Screen HUD",
                  "subtitle": "XYZ 10 64 -20",
                  "source": "backthread.minecraft",
                  "revision": 7,
                  "columns": 9,
                  "widgets": [
                    { "id": "mc_inv", "type": "slot_grid", "label": "Inventory", "slots": [
                      { "slotIndex": 9, "itemId": "minecraft:diamond_pickaxe", "name": "Diamond Pickaxe", "count": 1, "durability": 120, "maxDurability": 1561 }
                    ]}
                  ]
                }
                """;
            using var noAuthResp = await http.PostAsync("/v1/surface/push", new StringContent(mcJson, Encoding.UTF8, "application/json"), ct);
            Check.Equal(HttpStatusCode.Unauthorized, noAuthResp.StatusCode);

            // 3. Authenticated push succeeds & parses slot grid
            using var authReq = new HttpRequestMessage(HttpMethod.Post, "/v1/surface/push")
            {
                Content = new StringContent(mcJson, Encoding.UTF8, "application/json")
            };
            authReq.Headers.TryAddWithoutValidation("X-BackThread-Token", token);
            using var pushResp = await http.SendAsync(authReq, ct);
            Check.Equal(HttpStatusCode.OK, pushResp.StatusCode);
            Check.True(receivedDoc is not null);
            Check.Equal("minecraft", receivedDoc!.ProfileId);
            Check.Equal("Diamond Pickaxe", receivedDoc.Widgets[0].Slots![0].Name!);

            // 4. Enqueue an iPhone slot_tap event & verify Fabric long-poll picks it up
            server.EnqueueEvent(new CompanionSurfaceEvent("iphone-7", "minecraft", "mc_inv", "slot_tap", SlotIndex: 9, TimestampMs: 12345));
            using var evReq = new HttpRequestMessage(HttpMethod.Get, "/v1/surface/events?since=0&waitMs=500");
            evReq.Headers.TryAddWithoutValidation("X-BackThread-Token", token);
            using var evResp = await http.SendAsync(evReq, ct);
            Check.Equal(HttpStatusCode.OK, evResp.StatusCode);
            string evJson = await evResp.Content.ReadAsStringAsync(ct);
            using var parsed = JsonDocument.Parse(evJson);
            Check.Equal(1, parsed.RootElement.GetProperty("events").GetArrayLength());
            Check.Equal(9, parsed.RootElement.GetProperty("events")[0].GetProperty("slotIndex").GetInt32());
        });

        await test("stage5.multi-iphone-independent-surfaces-and-camera", async () =>
        {
            string dir = Path.Combine(root, "companion-coord");
            await using var coord = new CompanionSurfaceCoordinator(dir, enableOsHooks: false, preferredApiPort: 0);
            var pushedDocs = new List<(string DeviceId, string ProfileId)>();
            coord.SendSurfaceToPeerAsync = (devId, doc, _) =>
            {
                pushedDocs.Add((devId, doc.ProfileId));
                return Task.CompletedTask;
            };
            coord.Start();

            Check.Equal("minecraft", CompanionSurfaceCoordinator.ResolveAutoProfileId("javaw", "Minecraft 1.21.1 - Singleplayer"));
            Check.Equal("game", CompanionSurfaceCoordinator.ResolveAutoProfileId("eldenring", "ELDEN RING"));
            Check.Equal("vscode", CompanionSurfaceCoordinator.ResolveAutoProfileId("Code", "Program.cs - BackThread"));
            Check.Equal("browser", CompanionSurfaceCoordinator.ResolveAutoProfileId("chrome", "YouTube - Google Chrome"));
            Check.Equal("creative", CompanionSurfaceCoordinator.ResolveAutoProfileId("Photoshop", "Canvas.psd"));
            Check.Equal("chat", CompanionSurfaceCoordinator.ResolveAutoProfileId("Discord", "#general - Discord"));
            Check.Equal("default", CompanionSurfaceCoordinator.ResolveAutoProfileId("explorer", "Desktop"));

            Check.Equal(1280, Win32WindowPortalCapture.DefaultMaxWidth);
            Check.Equal(720, Win32WindowPortalCapture.DefaultMaxHeight);
            Check.Equal(88, Win32WindowPortalCapture.DefaultJpegQuality);

            foreach (string prof in new[] { "minecraft", "game", "vscode", "browser", "creative", "chat", "default" })
            {
                var built = coord.BuildSurfaceDocumentForProfile(prof);
                Check.True(built.Widgets.Length > 0);
            }

            coord.RegisterOrUpdatePeer("iphone-7", "iPhone 7", supportsCompanion: true, supportsPortal: true);
            coord.RegisterOrUpdatePeer("iphone-6", "iPhone 6", supportsCompanion: true, supportsPortal: true);

            coord.AssignDevice(new CompanionAssignRequest("iphone-7", "locked_profile", "minecraft"));
            var st = coord.AssignDevice(new CompanionAssignRequest("iphone-6", "window_portal", PortalWindowId: "99999"));
            Check.Equal(2, st.Devices.Length);

            var dev7 = st.Devices.Single(d => d.DeviceId == "iphone-7");
            var dev6 = st.Devices.Single(d => d.DeviceId == "iphone-6");
            Check.Equal("minecraft", dev7.ActiveProfileId);
            Check.Equal("window_portal", dev6.Mode);
            Check.Equal("99999", dev6.PortalWindowId);
        });

        await test("stage5.quick-test-push-and-trigger-deck-action", async () =>
        {
            string dir = Path.Combine(root, "companion-stage-b");
            await using var coord = new CompanionSurfaceCoordinator(dir, enableOsHooks: false, preferredApiPort: 0);
            var pushedDocs = new List<(string DeviceId, CompanionSurfaceDocument Doc)>();
            var triggered = new List<string>();
            coord.SendSurfaceToPeerAsync = (devId, doc, _) =>
            {
                pushedDocs.Add((devId, doc));
                return Task.CompletedTask;
            };
            coord.TriggerDeckAction = cmd =>
            {
                triggered.Add(cmd);
                return true;
            };
            coord.Start();
            coord.RegisterOrUpdatePeer("iphone-6", "iPhone 6", supportsCompanion: true, supportsPortal: true);

            var mcSnap = await coord.PushTestSurfaceAsync("iphone-6", "minecraft_demo", null, ct);
            Check.Equal("minecraft", mcSnap.Devices.Single().ActiveProfileId);
            Check.Equal("backthread.demo", pushedDocs[^1].Doc.Source);
            Check.True(pushedDocs[^1].Doc.Widgets.Any(w => w.Type == "slot_grid"));

            var portalSnap = await coord.PushTestSurfaceAsync("iphone-6", "window_portal", "77777", ct);
            Check.Equal("window_portal", portalSnap.Devices.Single().Mode);
            Check.Equal("77777", portalSnap.Devices.Single().PortalWindowId);
            Check.Equal("window_portal", pushedDocs[^1].Doc.ProfileId);

            var autoSnap = await coord.PushTestSurfaceAsync("iphone-6", "auto", null, ct);
            Check.Equal("auto", autoSnap.Devices.Single().Mode);

            await coord.HandleIncomingSurfaceEventAsync("iphone-6",
                new CompanionSurfaceEvent("iphone-6", "vscode", "vs_build", "deck:vs_build", Payload: "deck:vs_build"), ct);
            await coord.HandleIncomingSurfaceEventAsync("iphone-6",
                new CompanionSurfaceEvent("iphone-6", "creative", "cr_zoom", "dial_change", Value: 75.0), ct);
            await coord.HandleIncomingSurfaceEventAsync("iphone-6",
                new CompanionSurfaceEvent("iphone-6", "creative", "cr_zoom", "dial_change", Value: 25.0), ct);

            Check.Equal(3, triggered.Count);
            Check.Equal("deck:vs_build", triggered[0]);
            Check.Equal("deck:creative_dial_up", triggered[1]);
            Check.Equal("deck:creative_dial_down", triggered[2]);
        });

        await test("stageb.app-priority-zoom-vs-minecraft-and-pin-lock", async () =>
        {
            string dir = Path.Combine(root, "companion-priority");
            await using var coord = new CompanionSurfaceCoordinator(dir, enableOsHooks: false, preferredApiPort: 0);
            var pushed = new List<CompanionSurfaceDocument>();
            coord.SendSurfaceToPeerAsync = (_, doc, _) =>
            {
                pushed.Add(doc);
                return Task.CompletedTask;
            };
            coord.Start();
            coord.RegisterOrUpdatePeer("iphone-6", "iPhone 6", supportsCompanion: true, supportsPortal: true);

            // Default order places "meeting" above "minecraft"
            Check.Equal("meeting", coord.ResolvePrioritizedAutoProfile("Zoom", "Zoom Meeting", ["minecraft"]));

            // Reorder so "minecraft" takes priority over "meeting"
            var reordered = await coord.SetPriorityOrderAsync(["minecraft", "meeting", "vscode", "creative", "browser", "chat", "game", "default"], ct);
            Check.Equal("minecraft", reordered.ProfilePriorityOrder![0]);
            Check.Equal("minecraft", coord.ResolvePrioritizedAutoProfile("Zoom", "Zoom Meeting", ["minecraft"]));

            // Pin locks to "vscode" regardless of priority or foreground
            var pinned = await coord.SetPinAsync(new CompanionPinSetRequest("iphone-6", Pinned: true, ProfileId: "vscode"), ct);
            Check.Equal("vscode", pinned.Devices.Single().PinnedProfileId);
            Check.True(pushed[^1].Pinned);

            // Tapping Pin on iPhone unpins back to auto
            await coord.HandleIncomingSurfaceEventAsync("iphone-6",
                new CompanionSurfaceEvent("iphone-6", "vscode", "floating_pin", "pin_toggle"), ct);
            var unpinned = coord.GetStatusSnapshot();
            Check.True(string.IsNullOrEmpty(unpinned.Devices.Single().PinnedProfileId));
            Check.Equal("auto", unpinned.Devices.Single().Mode);
            Check.True(!pushed[^1].Pinned);
        });
    }
}

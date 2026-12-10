using System.Buffers.Binary;
using System.Text;
using BackThread.Events;
using BackThread.Host.Mesh;

namespace BackThread.Tests;

internal static class ClipboardAndNotificationMeshTests
{
    public static async Task RunAllAsync(Func<string, Func<Task>, Task> test, string root, CancellationToken ct)
    {
        await test("stage4.clipboard-sync-anti-echo-and-20-history-cap", async () =>
        {
            string dir = Path.Combine(root, "clipboard-stage4");
            using var coord = new ClipboardSyncCoordinator(dir, "win-pc1", "Main PC");

            var outbound = new List<ClipboardSyncWireMessage>();
            var appliedTexts = new List<string>();
            coord.BroadcastMessageAsync = (msg, _) =>
            {
                outbound.Add(msg);
                return Task.CompletedTask;
            };
            coord.ApplyLocalText = txt =>
            {
                appliedTexts.Add(txt);
                return true;
            };

            // 1. Local text triggers 1 broadcast; identical duplicate within 15s is suppressed.
            bool sent1 = await coord.OnLocalClipboardChangedAsync("Hello BackThread Mesh!", null, ct);
            bool sentDup = await coord.OnLocalClipboardChangedAsync("Hello BackThread Mesh!", null, ct);
            Check.True(sent1);
            Check.True(!sentDup);
            Check.Equal(1, outbound.Count);

            // 2. Remote message from mac-01 applies locally AND must NOT echo back to OnLocalClipboardChangedAsync
            string remoteText = "Copied from Hackintosh";
            string remoteSha = ClipboardSyncCoordinator.ComputeSha256Hex(Encoding.UTF8.GetBytes(remoteText));
            var remoteMsg = new ClipboardSyncWireMessage(
                OriginDeviceId: "mac-01",
                OriginName: "Hackintosh",
                Seq: 5,
                Mime: "text/plain",
                Sha256: remoteSha,
                Text: remoteText,
                TimestampMs: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            bool acceptedRemote = await coord.TryHandleWireMessageAsync(remoteMsg, "mac-01", ct);
            bool duplicateRemote = await coord.TryHandleWireMessageAsync(remoteMsg, "mac-01", ct);
            Check.True(acceptedRemote);
            Check.True(!duplicateRemote); // 15s anti-echo dedupe
            Check.True(appliedTexts.Contains(remoteText));

            // Simulate OS WM_CLIPBOARDUPDATE firing right after ApplyLocalText -> must suppress echo!
            bool echoSuppressed = await coord.OnLocalClipboardChangedAsync(remoteText, null, ct);
            Check.True(!echoSuppressed);

            // 3. Push 25 distinct items -> history stays bounded at 20
            for (int i = 0; i < 25; i++)
            {
                await coord.OnLocalClipboardChangedAsync($"Snippet #{i}", null, ct);
            }
            var snap = coord.GetStatusSnapshot(includeFullText: true);
            Check.Equal(20, snap.HistoryCount);
            Check.Equal(20, snap.History.Length);
        });

        await test("stage4.clipboard-dib-to-png-conversion", () =>
        {
            // Synthesize valid 4x4 32bpp BI_RGB top-down CF_DIB buffer
            byte[] dib = new byte[40 + 4 * 4 * 4];
            BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(0, 4), 40);
            BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(4, 4), 4);
            BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(8, 4), -4);
            BinaryPrimitives.WriteUInt16LittleEndian(dib.AsSpan(12, 2), 1);
            BinaryPrimitives.WriteUInt16LittleEndian(dib.AsSpan(14, 2), 32);
            BinaryPrimitives.WriteUInt32LittleEndian(dib.AsSpan(16, 4), 0);
            for (int i = 40; i < dib.Length; i += 4)
            {
                dib[i + 0] = 255; dib[i + 1] = 128; dib[i + 2] = 64; dib[i + 3] = 255;
            }
            byte[]? png = WindowsClipboardWatcher.TryConvertDibToPng(dib);
            Check.True(png is not null && png.Length > 32);
            Check.Equal((byte)137, png![0]);
            Check.Equal((byte)'P', png[1]);
            Check.Equal((byte)'N', png[2]);
            Check.Equal((byte)'G', png[3]);
            return Task.CompletedTask;
        });

        await test("stage4.notification-mesh-5s-dedupe-and-origin", () =>
        {
            var router = new EventRouter();
            DateTimeOffset t0 = new(2026, 12, 10, 10, 0, 0, TimeSpan.Zero);

            var e1 = new CompanionEvent("n-1", "com.discord", "Discord", "Ping!", 2, t0.AddMinutes(5), OriginDeviceId: "mac-1");
            var e2SameBodyNewId = new CompanionEvent("n-2", "COM.DISCORD", "Discord", "  Ping!  ", 2, t0.AddMinutes(5), OriginDeviceId: "win-1");
            var e3After5s = new CompanionEvent("n-3", "com.discord", "Discord", "Ping!", 2, t0.AddMinutes(5), OriginDeviceId: "mac-1");

            Check.True(router.Accept(e1, t0) is not null);
            // Same source|title|body inside 5s must be deduped even with different Event ID / origin (prevents OmniPush collision)
            Check.True(router.Accept(e2SameBodyNewId, t0.AddSeconds(3)) is null);
            // Accepted cleanly after 5s window expires
            Check.True(router.Accept(e3After5s, t0.AddSeconds(5.2)) is not null);
            return Task.CompletedTask;
        });
    }
}

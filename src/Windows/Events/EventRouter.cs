using System.Security.Cryptography;
using System.Text;

namespace BackThread.Events;

public sealed record CompanionEvent(
    string Id,
    string Source,
    string Title,
    string Body,
    int Priority,
    DateTimeOffset ExpiresUtc,
    bool Sensitive = false,
    string? AppName = null,
    string? Category = null,
    string? IconBase64 = null,
    DateTimeOffset? CreatedUtc = null,
    bool? FullscreenEligible = null,
    string? Style = null,
    string? OriginDeviceId = null);

public sealed class EventRouter
{
    public const int ContentDedupeWindowSeconds = 5;

    private readonly Queue<CompanionEvent> history = new();
    private readonly Dictionary<string, DateTimeOffset> seen = [];
    private readonly Dictionary<string, DateTimeOffset> recentContent = new(StringComparer.Ordinal);
    private readonly object gate = new();
    private DateTimeOffset window;
    private int inWindow;
    public bool HideSensitive { get; set; } = true;
    public HashSet<string> BlockedSources { get; } = new(StringComparer.OrdinalIgnoreCase);

    public static string MakeContentDedupeKey(string source, string title, string body)
    {
        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(body.Trim()))).ToLowerInvariant();
        return $"{source.Trim().ToLowerInvariant()}|{title.Trim()}|{hash}";
    }

    public CompanionEvent? Accept(CompanionEvent e, DateTimeOffset? now = null)
    {
        var time = now ?? DateTimeOffset.UtcNow;
        if (e.Id is not { Length: > 0 and <= 64 }
            || e.Source is not { Length: > 0 and <= 128 }
            || e.Title is null || e.Title.Length > 256
            || e.Body is null || e.Body.Length > 2048
            || e.Priority is < 0 or > 3
            || e.ExpiresUtc <= time
            || e.ExpiresUtc > time.AddDays(1)
            || e.AppName?.Length > 128
            || e.Category?.Length > 64
            || e.Style?.Length > 32
            || e.OriginDeviceId?.Length > 64
            || e.IconBase64?.Length > 24000)
            return null;

        string style = e.Style?.Trim().ToLowerInvariant() switch
        {
            "beacon" => "beacon",
            "spotlight" => "spotlight",
            _ => e.Priority >= 3 ? "beacon" : "standard"
        };
        string contentKey = MakeContentDedupeKey(e.Source, e.Title, e.Body);

        lock (gate)
        {
            if (BlockedSources.Contains(e.Source)) return null;
            if (seen.TryGetValue(e.Id, out DateTimeOffset existingExpiry) && existingExpiry > time) return null;
            if (recentContent.TryGetValue(contentKey, out DateTimeOffset dedupeUntil) && dedupeUntil > time) return null;
            if (seen.Count >= 64)
            {
                List<string>? expired = null;
                foreach (var pair in seen)
                {
                    if (pair.Value <= time)
                        (expired ??= []).Add(pair.Key);
                }
                if (expired is not null)
                {
                    foreach (var id in expired)
                        seen.Remove(id);
                }
            }
            if (recentContent.Count >= 64)
            {
                List<string>? expiredContent = null;
                foreach (var pair in recentContent)
                {
                    if (pair.Value <= time)
                        (expiredContent ??= []).Add(pair.Key);
                }
                if (expiredContent is not null)
                {
                    foreach (var ck in expiredContent)
                        recentContent.Remove(ck);
                }
            }
            if (time - window >= TimeSpan.FromSeconds(1)) { window = time; inWindow = 0; }
            if (++inWindow > 10) return null;
            if (seen.Count >= 256)
            {
                using var enumerator = seen.Keys.GetEnumerator();
                if (enumerator.MoveNext())
                    seen.Remove(enumerator.Current);
            }
            seen[e.Id] = e.ExpiresUtc;
            recentContent[contentKey] = time.AddSeconds(ContentDedupeWindowSeconds);
            e = e with
            {
                CreatedUtc = e.CreatedUtc ?? time,
                FullscreenEligible = e.FullscreenEligible ?? (e.Priority >= 3),
                Style = style
            };
            if (HideSensitive && e.Sensitive)
            {
                e = e with
                {
                    Title = "Private notification",
                    Body = "Open the source application on Windows",
                    Category = null,
                    IconBase64 = null,
                    Style = "standard"
                };
            }
            history.Enqueue(e);
            while (history.Count > 64) history.Dequeue();
            return e;
        }
    }

    public CompanionEvent[] History()
    {
        lock (gate) return history.Where(e => e.ExpiresUtc > DateTimeOffset.UtcNow).ToArray();
    }
}

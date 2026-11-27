using BackThread.Events;

namespace BackThread.Host;

public sealed record NotificationPreview(string Id, string Title, string Sender, string Preview, DateTimeOffset TimestampUtc);

/// <summary>Recent previews of events accepted by the connected agent. Only the redacted projection is retained.</summary>
public sealed class NotificationPreviewBuffer(TimeProvider? timeProvider = null)
{
    private const int Capacity = 50;
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(15);
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    private readonly Queue<(long Added, NotificationPreview Notification)> entries = new(Capacity);
    private readonly Lock gate = new();

    public void Add(CompanionEvent delivered)
    {
        var item = new NotificationPreview(
            delivered.Id,
            delivered.Title,
            string.IsNullOrWhiteSpace(delivered.AppName) ? delivered.Source : delivered.AppName,
            delivered.Body,
            (delivered.CreatedUtc ?? clock.GetUtcNow()).ToUniversalTime());
        lock (gate)
        {
            long now = clock.GetTimestamp();
            Prune(now);
            if (entries.Count == Capacity)
                entries.Dequeue();
            entries.Enqueue((now, item));
        }
    }

    public NotificationPreview[] Read()
    {
        lock (gate)
        {
            Prune(clock.GetTimestamp());
            return entries.Reverse().Select(entry => entry.Notification).ToArray();
        }
    }

    private void Prune(long now)
    {
        while (entries.TryPeek(out var entry) && clock.GetElapsedTime(entry.Added, now) >= Lifetime)
            entries.Dequeue();
    }
}

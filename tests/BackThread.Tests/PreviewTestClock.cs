namespace BackThread.Tests;

internal sealed class PreviewTestClock : TimeProvider
{
    private long elapsed;
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => elapsed;
    public override DateTimeOffset GetUtcNow() => Start.AddTicks(elapsed);
    public void Tick(TimeSpan duration) => elapsed += duration.Ticks;
}

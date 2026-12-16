namespace ServiceScheduler.Api.Domain.ValueObjects;

/// <summary>
/// Represents an immutable half-open UTC interval [StartUtc, EndUtc).
/// Adjacent intervals (e.g. 09:00-10:00 and 10:00-11:00) do NOT overlap.
/// </summary>
public readonly record struct TimeSlot
{
    public DateTimeOffset StartUtc { get; }
    public DateTimeOffset EndUtc { get; }

    public TimeSlot(DateTimeOffset startUtc, DateTimeOffset endUtc)
    {
        var normalizedStart = startUtc.ToUniversalTime();
        var normalizedEnd = endUtc.ToUniversalTime();

        if (normalizedEnd <= normalizedStart)
        {
            throw new ArgumentException("EndTimeUtc must be strictly greater than StartTimeUtc.", nameof(endUtc));
        }

        StartUtc = normalizedStart;
        EndUtc = normalizedEnd;
    }

    public static TimeSlot FromDuration(DateTimeOffset startUtc, int durationMinutes)
    {
        if (durationMinutes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(durationMinutes), "Duration must be positive.");
        }

        var normalizedStart = startUtc.ToUniversalTime();
        return new TimeSlot(normalizedStart, normalizedStart.AddMinutes(durationMinutes));
    }

    public static bool IsWholeMinute(DateTimeOffset timestamp) =>
        timestamp.Ticks % TimeSpan.TicksPerMinute == 0;

    public bool Overlaps(TimeSlot other) =>
        StartUtc < other.EndUtc && EndUtc > other.StartUtc;
}

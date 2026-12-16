using FluentAssertions;
using ServiceScheduler.Api.Domain.ValueObjects;

namespace ServiceScheduler.UnitTests;

[Trait("Category", "Unit")]
public sealed class TimeSlotTests
{
    [Fact]
    public void BackToBackSlots_DoNotOverlap()
    {
        var first = new TimeSlot(
            new DateTimeOffset(2026, 12, 21, 9, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 12, 21, 10, 0, 0, TimeSpan.Zero));
        var second = new TimeSlot(
            new DateTimeOffset(2026, 12, 21, 10, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 12, 21, 11, 0, 0, TimeSpan.Zero));

        first.Overlaps(second).Should().BeFalse();
        second.Overlaps(first).Should().BeFalse();
    }

    [Theory]
    [InlineData(9, 0, 10, 0, 9, 30, 10, 30)] // partial overlap
    [InlineData(9, 0, 11, 0, 9, 30, 10, 0)]  // enclosing overlap
    [InlineData(9, 0, 10, 0, 9, 0, 10, 0)]   // exact same slot
    public void OverlappingSlots_ReturnTrue(
        int s1H, int s1M, int e1H, int e1M,
        int s2H, int s2M, int e2H, int e2M)
    {
        var first = new TimeSlot(
            new DateTimeOffset(2026, 12, 21, s1H, s1M, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 12, 21, e1H, e1M, 0, TimeSpan.Zero));
        var second = new TimeSlot(
            new DateTimeOffset(2026, 12, 21, s2H, s2M, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 12, 21, e2H, e2M, 0, TimeSpan.Zero));

        first.Overlaps(second).Should().BeTrue();
        second.Overlaps(first).Should().BeTrue();
    }

    [Fact]
    public void NonZeroOffset_IsNormalizedToUtc()
    {
        var vietnamTime = new DateTimeOffset(2026, 12, 21, 16, 0, 0, TimeSpan.FromHours(7));
        var slot = TimeSlot.FromDuration(vietnamTime, 60);

        slot.StartUtc.Offset.Should().Be(TimeSpan.Zero);
        slot.StartUtc.Hour.Should().Be(9);
        slot.EndUtc.Offset.Should().Be(TimeSpan.Zero);
        slot.EndUtc.Hour.Should().Be(10);
    }

    [Fact]
    public void EndTimeNotGreaterThanStartTime_ThrowsArgumentException()
    {
        var t = new DateTimeOffset(2026, 12, 21, 9, 0, 0, TimeSpan.Zero);
        var act = () => new TimeSlot(t, t);
        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void IsWholeMinute_RejectsSecondsAndSubSeconds()
    {
        TimeSlot.IsWholeMinute(new DateTimeOffset(2026, 12, 21, 9, 30, 0, TimeSpan.Zero)).Should().BeTrue();
        TimeSlot.IsWholeMinute(new DateTimeOffset(2026, 12, 21, 9, 30, 15, TimeSpan.Zero)).Should().BeFalse();
        TimeSlot.IsWholeMinute(new DateTimeOffset(2026, 12, 21, 9, 30, 0, 500, TimeSpan.Zero)).Should().BeFalse();
    }
}

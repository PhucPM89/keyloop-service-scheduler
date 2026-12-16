using FluentAssertions;
using ServiceScheduler.Api.Domain.Policies;

namespace ServiceScheduler.UnitTests;

[Trait("Category", "Unit")]
public sealed class BookingKeyHelperTests
{
    [Fact]
    public void AdvisoryLockKey_IsDeterministicAcrossCallsAndDistinctAcrossDates()
    {
        var dealershipId = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var key1 = BookingKeyHelper.ComputeDealershipDayLockKey(dealershipId, new DateOnly(2026, 12, 21));
        var key2 = BookingKeyHelper.ComputeDealershipDayLockKey(dealershipId, new DateOnly(2026, 12, 21));
        var nextDayKey = BookingKeyHelper.ComputeDealershipDayLockKey(dealershipId, new DateOnly(2026, 12, 22));

        key1.Should().Be(key2);
        key1.Should().NotBe(nextDayKey);
    }

    [Fact]
    public void CanonicalBookingHash_TreatsEquivalentUtcAndOffsetTimestampsAsIdentical()
    {
        var d = Guid.NewGuid();
        var c = Guid.NewGuid();
        var v = Guid.NewGuid();
        var s = Guid.NewGuid();

        var utcTime = new DateTimeOffset(2026, 12, 21, 9, 0, 0, TimeSpan.Zero);
        var vnTime = new DateTimeOffset(2026, 12, 21, 16, 0, 0, TimeSpan.FromHours(7));

        var h1 = BookingKeyHelper.ComputeCanonicalBookingHash(d, c, v, s, utcTime);
        var h2 = BookingKeyHelper.ComputeCanonicalBookingHash(d, c, v, s, vnTime);

        h1.Should().Be(h2);
    }

    [Theory]
    [InlineData("req-123_abc.xyz", true)]
    [InlineData("   ", true)]
    [InlineData("bad\r\nheader", false)]
    [InlineData("has spaces inside", false)]
    public void TryNormalizeIdempotencyKey_ValidatesFormatSafely(string raw, bool expectedValid)
    {
        var ok = BookingKeyHelper.TryNormalizeIdempotencyKey(raw, out _);
        ok.Should().Be(expectedValid);
    }

    [Fact]
    public void SanitizeOrCreateCorrelationId_RejectsHeaderInjectionAndOverlongValues()
    {
        BookingKeyHelper.SanitizeOrCreateCorrelationId("valid-corr_id.01").Should().Be("valid-corr_id.01");

        var injected = BookingKeyHelper.SanitizeOrCreateCorrelationId("evil\r\nX-Injected: true");
        injected.Should().NotContain("\r").And.NotContain("\n").And.HaveLength(32);

        var overlong = BookingKeyHelper.SanitizeOrCreateCorrelationId(new string('a', 200));
        overlong.Should().HaveLength(32);
    }
}

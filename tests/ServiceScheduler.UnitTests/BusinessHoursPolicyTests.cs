using FluentAssertions;
using Microsoft.Extensions.Time.Testing;
using ServiceScheduler.Api.Domain.Entities;
using ServiceScheduler.Api.Domain.Exceptions;
using ServiceScheduler.Api.Domain.Policies;
using ServiceScheduler.Api.Domain.ValueObjects;

namespace ServiceScheduler.UnitTests;

[Trait("Category", "Unit")]
public sealed class BusinessHoursPolicyTests
{
    private static Dealership CreateLondonDealership() =>
        new()
        {
            Id = Guid.NewGuid(),
            Name = "Keyloop London Flagship",
            TimeZoneId = "Europe/London",
            OperatingHours = new List<DealershipOperatingHour>
            {
                new() { DayOfWeek = DayOfWeek.Monday, OpenTime = new TimeOnly(8, 0), CloseTime = new TimeOnly(18, 0), IsClosed = false },
                new() { DayOfWeek = DayOfWeek.Tuesday, OpenTime = new TimeOnly(8, 0), CloseTime = new TimeOnly(18, 0), IsClosed = false },
                new() { DayOfWeek = DayOfWeek.Wednesday, OpenTime = new TimeOnly(8, 0), CloseTime = new TimeOnly(18, 0), IsClosed = false },
                new() { DayOfWeek = DayOfWeek.Thursday, OpenTime = new TimeOnly(8, 0), CloseTime = new TimeOnly(18, 0), IsClosed = false },
                new() { DayOfWeek = DayOfWeek.Friday, OpenTime = new TimeOnly(8, 0), CloseTime = new TimeOnly(18, 0), IsClosed = false },
                new() { DayOfWeek = DayOfWeek.Saturday, OpenTime = new TimeOnly(9, 0), CloseTime = new TimeOnly(13, 0), IsClosed = false },
                new() { DayOfWeek = DayOfWeek.Sunday, OpenTime = null, CloseTime = null, IsClosed = true }
            }
        };

    [Fact]
    public void AppointmentFinishingExactlyAtCloseTime_IsAllowed()
    {
        var dealership = CreateLondonDealership();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 21, 8, 0, 0, TimeSpan.Zero));
        var slot = TimeSlot.FromDuration(new DateTimeOffset(2026, 12, 21, 17, 0, 0, TimeSpan.Zero), 60);

        var act = () => BusinessHoursPolicy.ValidateForBooking(dealership, slot, clock);
        act.Should().NotThrow();
    }

    [Fact]
    public void AppointmentOverflowingSaturdayCloseTime_ThrowsOutsideBusinessHours()
    {
        var dealership = CreateLondonDealership();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 21, 8, 0, 0, TimeSpan.Zero));
        // 2026-12-26 is Saturday (closes 13:00): 12:30 + 60m = 13:30 -> outside
        var slot = TimeSlot.FromDuration(new DateTimeOffset(2026, 12, 26, 12, 30, 0, TimeSpan.Zero), 60);

        var act = () => BusinessHoursPolicy.ValidateForBooking(dealership, slot, clock);
        act.Should().Throw<BusinessRuleException>()
            .Which.ErrorCode.Should().Be("OUTSIDE_BUSINESS_HOURS");
    }

    [Fact]
    public void SundayBooking_ThrowsDealershipClosed()
    {
        var dealership = CreateLondonDealership();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 21, 8, 0, 0, TimeSpan.Zero));
        // 2026-12-27 is Sunday
        var slot = TimeSlot.FromDuration(new DateTimeOffset(2026, 12, 27, 10, 0, 0, TimeSpan.Zero), 60);

        var act = () => BusinessHoursPolicy.ValidateForBooking(dealership, slot, clock);
        act.Should().Throw<BusinessRuleException>()
            .Which.ErrorCode.Should().Be("DEALERSHIP_CLOSED");
    }

    [Fact]
    public void PastTime_And_Beyond90DayHorizon_AreRejected()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 21, 10, 0, 0, TimeSpan.Zero));

        var pastAct = () => BusinessHoursPolicy.ValidateTimestampWindow(
            new DateTimeOffset(2026, 12, 21, 9, 30, 0, TimeSpan.Zero), clock);
        pastAct.Should().Throw<BusinessRuleException>()
            .Which.ErrorCode.Should().Be("APPOINTMENT_IN_PAST");

        var farFutureAct = () => BusinessHoursPolicy.ValidateTimestampWindow(
            new DateTimeOffset(2027, 4, 1, 10, 0, 0, TimeSpan.Zero), clock);
        farFutureAct.Should().Throw<BusinessRuleException>()
            .Which.ErrorCode.Should().Be("MAX_BOOKING_HORIZON_EXCEEDED");
    }

    [Fact]
    public void LondonDst_SummerBstVersusWinterGmt_IsEvaluatedAccurately()
    {
        var dealership = CreateLondonDealership();

        // July 20, 2026 is Monday in BST (UTC+1): 07:00 UTC == 08:00 local (OPEN!)
        var summerClock = new FakeTimeProvider(new DateTimeOffset(2026, 7, 19, 12, 0, 0, TimeSpan.Zero));
        var summerSlot = TimeSlot.FromDuration(new DateTimeOffset(2026, 7, 20, 7, 0, 0, TimeSpan.Zero), 60);
        BusinessHoursPolicy.EvaluateOperatingHours(dealership, summerSlot).IsOpen.Should().BeTrue();
        var summerAct = () => BusinessHoursPolicy.ValidateForBooking(dealership, summerSlot, summerClock);
        summerAct.Should().NotThrow();

        // Dec 21, 2026 is Monday in GMT (UTC+0): 07:00 UTC == 07:00 local (BEFORE 08:00 OPEN!)
        var winterSlot = TimeSlot.FromDuration(new DateTimeOffset(2026, 12, 21, 7, 0, 0, TimeSpan.Zero), 60);
        var winterCheck = BusinessHoursPolicy.EvaluateOperatingHours(dealership, winterSlot);
        winterCheck.IsOpen.Should().BeFalse();
        winterCheck.ErrorCode.Should().Be("OUTSIDE_BUSINESS_HOURS");
    }

    [Fact]
    public void InvalidTimeZoneId_FailsFastInsteadOfFallingBackToUtc()
    {
        var badDealership = new Dealership
        {
            Id = Guid.NewGuid(),
            Name = "Broken TZ Dealership",
            TimeZoneId = "Mars/Olympus_Mons"
        };
        var slot = TimeSlot.FromDuration(new DateTimeOffset(2026, 12, 21, 10, 0, 0, TimeSpan.Zero), 60);

        var act = () => BusinessHoursPolicy.EvaluateOperatingHours(badDealership, slot);
        act.Should().Throw<InvalidOperationException>();
    }
}

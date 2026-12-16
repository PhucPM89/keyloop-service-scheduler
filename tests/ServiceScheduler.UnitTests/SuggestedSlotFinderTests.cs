using FluentAssertions;
using Microsoft.Extensions.Time.Testing;
using ServiceScheduler.Api.Domain.Entities;
using ServiceScheduler.Api.Domain.Policies;

namespace ServiceScheduler.UnitTests;

[Trait("Category", "Unit")]
public sealed class SuggestedSlotFinderTests
{
    private static Dealership CreateDealership() =>
        new()
        {
            Id = Guid.Parse("11111111-1111-1111-1111-111111111111"),
            Name = "Keyloop London",
            TimeZoneId = "Europe/London",
            OperatingHours = new List<DealershipOperatingHour>
            {
                new() { DayOfWeek = DayOfWeek.Monday, OpenTime = new TimeOnly(8, 0), CloseTime = new TimeOnly(12, 0), IsClosed = false },
                new() { DayOfWeek = DayOfWeek.Sunday, OpenTime = null, CloseTime = null, IsClosed = true }
            }
        };

    [Fact]
    public void SnapsForwardToClean30MinuteBoundaries_AndSkipsVehicleConflicts()
    {
        var dealership = CreateDealership();
        var bay = new ServiceBay { Id = Guid.NewGuid(), DealershipId = dealership.Id, BayNumber = "G1", BayType = "GENERAL", IsActive = true };
        var techId = Guid.NewGuid();
        var tech = new Technician
        {
            Id = techId,
            DealershipId = dealership.Id,
            FullName = "Alex",
            IsActive = true,
            Skills = new List<TechnicianSkill> { new() { TechnicianId = techId, SkillCode = "OIL_CHANGE" } }
        };
        var service = new ServiceType
        {
            Id = Guid.NewGuid(),
            Code = "OIL_CHANGE",
            DurationMinutes = 60,
            RequiredSkill = "OIL_CHANGE",
            RequiredBayType = "GENERAL"
        };

        var vehicleId = Guid.NewGuid();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 21, 7, 0, 0, TimeSpan.Zero));

        // Vehicle is booked 09:00-10:00 at another dealership
        var existing = new[]
        {
            new Appointment
            {
                Id = Guid.NewGuid(),
                DealershipId = Guid.NewGuid(),
                VehicleId = vehicleId,
                ServiceBayId = Guid.NewGuid(),
                TechnicianId = Guid.NewGuid(),
                StartTimeUtc = new DateTimeOffset(2026, 12, 21, 9, 0, 0, TimeSpan.Zero),
                EndTimeUtc = new DateTimeOffset(2026, 12, 21, 10, 0, 0, TimeSpan.Zero),
                Status = AppointmentStatus.Confirmed
            }
        };

        // Request at unaligned 09:07 -> 09:30 still overlaps 09:00-10:00 -> next valid slots are 10:00, 10:30, 11:00 (11:30 would exceed 12:00 close!)
        var suggestions = SuggestedSlotFinder.FindNextAvailableSlots(
            dealership,
            service,
            new DateTimeOffset(2026, 12, 21, 9, 7, 0, TimeSpan.Zero),
            vehicleId,
            new[] { bay },
            new[] { tech },
            existing,
            clock);

        suggestions.Select(s => s.StartUtc).Should().Equal(
            new DateTimeOffset(2026, 12, 21, 10, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 12, 21, 10, 30, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 12, 21, 11, 0, 0, TimeSpan.Zero));
    }

    [Fact]
    public void RequestBeforeOpenTime_SuggestsOpeningSlotsSameMorning()
    {
        var dealership = CreateDealership();
        var bay = new ServiceBay { Id = Guid.NewGuid(), DealershipId = dealership.Id, BayNumber = "G1", BayType = "GENERAL", IsActive = true };
        var techId = Guid.NewGuid();
        var tech = new Technician
        {
            Id = techId,
            DealershipId = dealership.Id,
            FullName = "Alex",
            IsActive = true,
            Skills = new List<TechnicianSkill> { new() { TechnicianId = techId, SkillCode = "OIL_CHANGE" } }
        };
        var service = new ServiceType
        {
            Id = Guid.NewGuid(),
            Code = "OIL_CHANGE",
            DurationMinutes = 60,
            RequiredSkill = "OIL_CHANGE",
            RequiredBayType = "GENERAL"
        };

        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 21, 7, 0, 0, TimeSpan.Zero));

        var suggestions = SuggestedSlotFinder.FindNextAvailableSlots(
            dealership,
            service,
            new DateTimeOffset(2026, 12, 21, 7, 55, 0, TimeSpan.Zero),
            vehicleId: null,
            new[] { bay },
            new[] { tech },
            Array.Empty<Appointment>(),
            clock);

        suggestions.Select(s => s.StartUtc).Should().Equal(
            new DateTimeOffset(2026, 12, 21, 8, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 12, 21, 8, 30, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 12, 21, 9, 0, 0, TimeSpan.Zero));
    }
}

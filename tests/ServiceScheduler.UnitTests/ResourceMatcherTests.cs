using FluentAssertions;
using ServiceScheduler.Api.Domain.Entities;
using ServiceScheduler.Api.Domain.Policies;
using ServiceScheduler.Api.Domain.ValueObjects;

namespace ServiceScheduler.UnitTests;

[Trait("Category", "Unit")]
public sealed class ResourceMatcherTests
{
    private readonly Dealership _dealership = new()
    {
        Id = Guid.Parse("11111111-1111-1111-1111-111111111111"),
        Name = "Keyloop London",
        TimeZoneId = "Europe/London"
    };

    private readonly ServiceType _oilChange = new()
    {
        Id = Guid.NewGuid(),
        Code = "OIL_CHANGE",
        Name = "Oil Change",
        DurationMinutes = 60,
        RequiredSkill = "OIL_CHANGE",
        RequiredBayType = "GENERAL"
    };

    [Fact]
    public void WhenDailyLoadIsTied_PrefersLeastSpecializedTechnicianToPreserveSpecialists()
    {
        var bay = new ServiceBay { Id = Guid.NewGuid(), DealershipId = _dealership.Id, BayNumber = "G1", BayType = "GENERAL", IsActive = true };

        var specialistId = Guid.NewGuid();
        var specialist = new Technician
        {
            Id = specialistId,
            DealershipId = _dealership.Id,
            FullName = "Aaron Specialist", // Alphabetically first, but has 3 skills!
            IsActive = true,
            Skills = new List<TechnicianSkill>
            {
                new() { TechnicianId = specialistId, SkillCode = "OIL_CHANGE" },
                new() { TechnicianId = specialistId, SkillCode = "BRAKES" },
                new() { TechnicianId = specialistId, SkillCode = "EV_DIAGNOSTICS" }
            }
        };

        var generalistId = Guid.NewGuid();
        var generalist = new Technician
        {
            Id = generalistId,
            DealershipId = _dealership.Id,
            FullName = "Zoe Generalist", // Alphabetically last, but has only 1 skill!
            IsActive = true,
            Skills = new List<TechnicianSkill>
            {
                new() { TechnicianId = generalistId, SkillCode = "OIL_CHANGE" }
            }
        };

        var slot = TimeSlot.FromDuration(new DateTimeOffset(2026, 12, 21, 9, 0, 0, TimeSpan.Zero), 60);

        var result = ResourceMatcher.FindAvailableResources(
            _dealership,
            slot,
            _oilChange,
            vehicleId: Guid.NewGuid(),
            dealershipBays: new[] { bay },
            dealershipTechnicians: new[] { specialist, generalist },
            existingAppointments: Array.Empty<Appointment>());

        result.IsAvailable.Should().BeTrue();
        result.RecommendedTechnician!.Id.Should().Be(generalistId);
    }

    [Fact]
    public void LoadBalancing_PicksLessLoadedBayAndTechnician()
    {
        var bay1 = new ServiceBay { Id = Guid.NewGuid(), DealershipId = _dealership.Id, BayNumber = "G1", BayType = "GENERAL", IsActive = true };
        var bay2 = new ServiceBay { Id = Guid.NewGuid(), DealershipId = _dealership.Id, BayNumber = "G2", BayType = "GENERAL", IsActive = true };

        var tech1 = CreateTech(_dealership.Id, "Tech A", "OIL_CHANGE");
        var tech2 = CreateTech(_dealership.Id, "Tech B", "OIL_CHANGE");

        // Bay1 and Tech1 already worked 08:00-09:00 today
        var earlierBooking = new Appointment
        {
            Id = Guid.NewGuid(),
            DealershipId = _dealership.Id,
            VehicleId = Guid.NewGuid(),
            ServiceBayId = bay1.Id,
            TechnicianId = tech1.Id,
            StartTimeUtc = new DateTimeOffset(2026, 12, 21, 8, 0, 0, TimeSpan.Zero),
            EndTimeUtc = new DateTimeOffset(2026, 12, 21, 9, 0, 0, TimeSpan.Zero),
            Status = AppointmentStatus.Confirmed
        };

        var slot = TimeSlot.FromDuration(new DateTimeOffset(2026, 12, 21, 10, 0, 0, TimeSpan.Zero), 60);

        var result = ResourceMatcher.FindAvailableResources(
            _dealership,
            slot,
            _oilChange,
            Guid.NewGuid(),
            new[] { bay1, bay2 },
            new[] { tech1, tech2 },
            new[] { earlierBooking });

        result.IsAvailable.Should().BeTrue();
        result.RecommendedBay!.Id.Should().Be(bay2.Id);
        result.RecommendedTechnician!.Id.Should().Be(tech2.Id);
    }

    [Fact]
    public void CancelledAppointments_DoNotBlockResources()
    {
        var bay = new ServiceBay { Id = Guid.NewGuid(), DealershipId = _dealership.Id, BayNumber = "G1", BayType = "GENERAL", IsActive = true };
        var tech = CreateTech(_dealership.Id, "Tech A", "OIL_CHANGE");
        var vehicleId = Guid.NewGuid();

        var cancelled = new Appointment
        {
            Id = Guid.NewGuid(),
            DealershipId = _dealership.Id,
            VehicleId = vehicleId,
            ServiceBayId = bay.Id,
            TechnicianId = tech.Id,
            StartTimeUtc = new DateTimeOffset(2026, 12, 21, 9, 0, 0, TimeSpan.Zero),
            EndTimeUtc = new DateTimeOffset(2026, 12, 21, 10, 0, 0, TimeSpan.Zero),
            Status = AppointmentStatus.Cancelled
        };

        var slot = TimeSlot.FromDuration(new DateTimeOffset(2026, 12, 21, 9, 0, 0, TimeSpan.Zero), 60);

        var result = ResourceMatcher.FindAvailableResources(
            _dealership, slot, _oilChange, vehicleId, new[] { bay }, new[] { tech }, new[] { cancelled });

        result.IsAvailable.Should().BeTrue();
    }

    [Fact]
    public void VehicleBookedAtDifferentDealership_FlagsVehicleAlreadyBooked()
    {
        var bay = new ServiceBay { Id = Guid.NewGuid(), DealershipId = _dealership.Id, BayNumber = "G1", BayType = "GENERAL", IsActive = true };
        var tech = CreateTech(_dealership.Id, "Tech A", "OIL_CHANGE");
        var vehicleId = Guid.NewGuid();

        var otherDealershipBooking = new Appointment
        {
            Id = Guid.NewGuid(),
            DealershipId = Guid.NewGuid(), // Different dealership!
            VehicleId = vehicleId,
            ServiceBayId = Guid.NewGuid(),
            TechnicianId = Guid.NewGuid(),
            StartTimeUtc = new DateTimeOffset(2026, 12, 21, 9, 0, 0, TimeSpan.Zero),
            EndTimeUtc = new DateTimeOffset(2026, 12, 21, 10, 0, 0, TimeSpan.Zero),
            Status = AppointmentStatus.Confirmed
        };

        var slot = TimeSlot.FromDuration(new DateTimeOffset(2026, 12, 21, 9, 30, 0, TimeSpan.Zero), 60);

        var result = ResourceMatcher.FindAvailableResources(
            _dealership, slot, _oilChange, vehicleId, new[] { bay }, new[] { tech }, new[] { otherDealershipBooking });

        result.IsAvailable.Should().BeFalse();
        result.VehicleAlreadyBooked.Should().BeTrue();
        result.GetUnavailabilityReason().Should().Be("VEHICLE_ALREADY_BOOKED");
    }

    [Fact]
    public void DealershipWithoutCapableBay_ReportsServiceNotSupported()
    {
        var liftBay = new ServiceBay { Id = Guid.NewGuid(), DealershipId = _dealership.Id, BayNumber = "L1", BayType = "LIFT", IsActive = true };
        var tech = CreateTech(_dealership.Id, "Tech A", "OIL_CHANGE");
        var slot = TimeSlot.FromDuration(new DateTimeOffset(2026, 12, 21, 9, 0, 0, TimeSpan.Zero), 60);

        var result = ResourceMatcher.FindAvailableResources(
            _dealership, slot, _oilChange, Guid.NewGuid(), new[] { liftBay }, new[] { tech }, Array.Empty<Appointment>());

        result.IsSupportedAtDealership.Should().BeFalse();
        result.GetUnavailabilityReason().Should().Be("SERVICE_NOT_SUPPORTED_AT_DEALERSHIP");
    }

    private static Technician CreateTech(Guid dealershipId, string name, params string[] skills)
    {
        var id = Guid.NewGuid();
        return new Technician
        {
            Id = id,
            DealershipId = dealershipId,
            FullName = name,
            IsActive = true,
            Skills = skills.Select(s => new TechnicianSkill { TechnicianId = id, SkillCode = s }).ToList()
        };
    }
}

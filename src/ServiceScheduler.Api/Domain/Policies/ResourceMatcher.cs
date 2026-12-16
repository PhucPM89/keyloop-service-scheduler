using ServiceScheduler.Api.Domain.Entities;
using ServiceScheduler.Api.Domain.ValueObjects;

namespace ServiceScheduler.Api.Domain.Policies;

public sealed record ResourceMatchResult(
    bool HasCapableBay,
    bool HasCapableTechnician,
    bool VehicleAlreadyBooked,
    IReadOnlyList<ServiceBay> AvailableBays,
    IReadOnlyList<Technician> AvailableTechnicians)
{
    public bool IsSupportedAtDealership => HasCapableBay && HasCapableTechnician;

    public bool IsAvailable =>
        IsSupportedAtDealership &&
        !VehicleAlreadyBooked &&
        AvailableBays.Count > 0 &&
        AvailableTechnicians.Count > 0;

    public ServiceBay? RecommendedBay => AvailableBays.FirstOrDefault();
    public Technician? RecommendedTechnician => AvailableTechnicians.FirstOrDefault();

    public string? GetUnavailabilityReason()
    {
        if (!IsSupportedAtDealership) return "SERVICE_NOT_SUPPORTED_AT_DEALERSHIP";
        if (VehicleAlreadyBooked) return "VEHICLE_ALREADY_BOOKED";
        if (AvailableBays.Count == 0) return "NO_BAY_AVAILABLE";
        if (AvailableTechnicians.Count == 0) return "NO_TECHNICIAN_AVAILABLE";
        return null;
    }
}

public static class ResourceMatcher
{
    public static ResourceMatchResult FindAvailableResources(
        Dealership dealership,
        TimeSlot requestedSlot,
        ServiceType serviceType,
        Guid? vehicleId,
        IEnumerable<ServiceBay> dealershipBays,
        IEnumerable<Technician> dealershipTechnicians,
        IEnumerable<Appointment> existingAppointments)
    {
        var capableBays = dealershipBays
            .Where(b => b.IsActive &&
                        b.DealershipId == dealership.Id &&
                        string.Equals(b.BayType, serviceType.RequiredBayType, StringComparison.OrdinalIgnoreCase))
            .ToList();

        var capableTechnicians = dealershipTechnicians
            .Where(t => t.IsActive &&
                        t.DealershipId == dealership.Id &&
                        t.Skills.Any(s => string.Equals(s.SkillCode, serviceType.RequiredSkill, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        if (capableBays.Count == 0 || capableTechnicians.Count == 0)
        {
            return new ResourceMatchResult(
                capableBays.Count > 0,
                capableTechnicians.Count > 0,
                false,
                Array.Empty<ServiceBay>(),
                Array.Empty<Technician>());
        }

        var confirmed = existingAppointments
            .Where(a => a.Status == AppointmentStatus.Confirmed)
            .ToList();

        var overlappingAll = confirmed
            .Where(a => requestedSlot.Overlaps(new TimeSlot(a.StartTimeUtc, a.EndTimeUtc)))
            .ToList();

        // Check global vehicle overlap across ALL dealerships
        var vehicleAlreadyBooked = vehicleId.HasValue &&
            overlappingAll.Any(a => a.VehicleId == vehicleId.Value);

        var overlappingAtDealership = overlappingAll
            .Where(a => a.DealershipId == dealership.Id)
            .ToList();

        var busyBayIds = overlappingAtDealership.Select(a => a.ServiceBayId).ToHashSet();
        var busyTechIds = overlappingAtDealership.Select(a => a.TechnicianId).ToHashSet();

        // Compute daily load strictly for this dealership on the dealership's local date
        var targetLocalDate = BusinessHoursPolicy.GetLocalDate(dealership, requestedSlot.StartUtc);
        var sameDayAtDealership = confirmed
            .Where(a => a.DealershipId == dealership.Id &&
                        BusinessHoursPolicy.GetLocalDate(dealership, a.StartTimeUtc) == targetLocalDate)
            .ToList();

        var bayLoad = sameDayAtDealership
            .GroupBy(a => a.ServiceBayId)
            .ToDictionary(g => g.Key, g => g.Count());

        var techLoad = sameDayAtDealership
            .GroupBy(a => a.TechnicianId)
            .ToDictionary(g => g.Key, g => g.Count());

        var availableBays = capableBays
            .Where(b => !busyBayIds.Contains(b.Id))
            .OrderBy(b => bayLoad.GetValueOrDefault(b.Id, 0))
            .ThenBy(b => b.BayNumber, StringComparer.Ordinal)
            .ThenBy(b => b.Id)
            .ToList();

        // Balance daily workload first, then prefer least-specialized technicians
        // so rare specialists stay available for complex jobs.
        var availableTechnicians = capableTechnicians
            .Where(t => !busyTechIds.Contains(t.Id))
            .OrderBy(t => techLoad.GetValueOrDefault(t.Id, 0))
            .ThenBy(t => t.Skills.Count)
            .ThenBy(t => t.FullName, StringComparer.Ordinal)
            .ThenBy(t => t.Id)
            .ToList();

        return new ResourceMatchResult(
            true,
            true,
            vehicleAlreadyBooked,
            availableBays,
            availableTechnicians);
    }
}

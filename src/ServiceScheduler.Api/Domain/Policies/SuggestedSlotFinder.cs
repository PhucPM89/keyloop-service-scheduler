using ServiceScheduler.Api.Domain.Entities;
using ServiceScheduler.Api.Domain.ValueObjects;

namespace ServiceScheduler.Api.Domain.Policies;

public static class SuggestedSlotFinder
{
    public const int DefaultStepMinutes = 30;
    public const int DefaultMaxSuggestions = 3;
    private const int MaxSearchSteps = 48; // Hard upper bound: 24 hours in 30-min steps

    /// <summary>
    /// Searches forward in UTC on clean 30-minute boundaries within the same dealership local day.
    /// Never converts local times back to UTC, keeping it 100% immune to DST gap/ambiguity exceptions.
    /// </summary>
    public static IReadOnlyList<TimeSlot> FindNextAvailableSlots(
        Dealership dealership,
        ServiceType serviceType,
        DateTimeOffset requestedStartUtc,
        Guid? vehicleId,
        IReadOnlyCollection<ServiceBay> dealershipBays,
        IReadOnlyCollection<Technician> dealershipTechnicians,
        IReadOnlyCollection<Appointment> existingAppointments,
        TimeProvider timeProvider,
        int maxSuggestions = DefaultMaxSuggestions,
        int stepMinutes = DefaultStepMinutes)
    {
        if (maxSuggestions <= 0 || stepMinutes <= 0)
        {
            return Array.Empty<TimeSlot>();
        }

        var normalizedRequested = requestedStartUtc.ToUniversalTime();
        var targetLocalDate = BusinessHoursPolicy.GetLocalDate(dealership, normalizedRequested);

        var operatingHour = dealership.OperatingHours
            .FirstOrDefault(h => h.DayOfWeek == targetLocalDate.DayOfWeek);
        if (operatingHour is null || operatingHour.IsClosed ||
            operatingHour.OpenTime is null || operatingHour.CloseTime is null)
        {
            return Array.Empty<TimeSlot>();
        }

        var nowUtc = timeProvider.GetUtcNow();
        var baseUtc = normalizedRequested > nowUtc ? normalizedRequested : nowUtc;
        var firstCandidateUtc = SnapStrictlyForward(baseUtc, stepMinutes);

        var suggestions = new List<TimeSlot>(maxSuggestions);

        for (var step = 0; step < MaxSearchSteps && suggestions.Count < maxSuggestions; step++)
        {
            var candidateStartUtc = firstCandidateUtc.AddMinutes(step * stepMinutes);
            var candidateLocalDate = BusinessHoursPolicy.GetLocalDate(dealership, candidateStartUtc);

            if (candidateLocalDate > targetLocalDate)
            {
                break;
            }

            if (candidateLocalDate < targetLocalDate)
            {
                continue;
            }

            var candidateSlot = TimeSlot.FromDuration(candidateStartUtc, serviceType.DurationMinutes);
            var hoursCheck = BusinessHoursPolicy.EvaluateOperatingHours(dealership, candidateSlot);
            if (!hoursCheck.IsOpen)
            {
                continue;
            }

            var match = ResourceMatcher.FindAvailableResources(
                dealership,
                candidateSlot,
                serviceType,
                vehicleId,
                dealershipBays,
                dealershipTechnicians,
                existingAppointments);

            if (!match.IsSupportedAtDealership)
            {
                return Array.Empty<TimeSlot>();
            }

            if (match.IsAvailable)
            {
                suggestions.Add(candidateSlot);
            }
        }

        return suggestions;
    }

    public static DateTimeOffset SnapStrictlyForward(DateTimeOffset utcTime, int stepMinutes)
    {
        var normalized = utcTime.ToUniversalTime();
        var intervalTicks = TimeSpan.FromMinutes(stepMinutes).Ticks;
        var nextTicks = ((normalized.Ticks / intervalTicks) + 1) * intervalTicks;
        return new DateTimeOffset(nextTicks, TimeSpan.Zero);
    }
}

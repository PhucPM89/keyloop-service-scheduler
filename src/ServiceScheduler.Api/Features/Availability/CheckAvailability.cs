using System.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using ServiceScheduler.Api.Domain.Exceptions;
using ServiceScheduler.Api.Domain.Policies;
using ServiceScheduler.Api.Domain.ValueObjects;
using ServiceScheduler.Api.Features.Contracts;
using ServiceScheduler.Api.Infrastructure.Observability;
using ServiceScheduler.Api.Infrastructure.Persistence;

namespace ServiceScheduler.Api.Features.Availability;

public sealed record AvailabilityCheckResponse(
    bool IsAvailable,
    string? UnavailabilityReason,
    DateTimeOffset StartTimeUtc,
    DateTimeOffset EndTimeUtc,
    ServiceTypeSummaryDto ServiceType,
    IReadOnlyList<ServiceBaySummaryDto> AvailableBays,
    IReadOnlyList<TechnicianSummaryDto> AvailableTechnicians,
    IReadOnlyList<TimeSlotDto> SuggestedSlots);

public static class CheckAvailabilityEndpoint
{
    public static IEndpointRouteBuilder MapCheckAvailability(this IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/v1/availability", HandleAsync)
            .WithTags("Availability")
            .WithName("CheckAvailability")
            .WithSummary("Check real-time ServiceBay and qualified Technician availability")
            .WithDescription("Checks whether both a compatible ServiceBay and qualified Technician (and optionally the specified Vehicle across all dealerships) are free for the entire service duration. Returns up to 3 suggested alternative slots when unavailable.")
            .Produces<AvailabilityCheckResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound);

        return routes;
    }

    private static async Task<IResult> HandleAsync(
        [FromQuery] Guid dealershipId,
        [FromQuery] Guid serviceTypeId,
        [FromQuery] DateTimeOffset startTimeUtc,
        [FromQuery] Guid? vehicleId,
        AppDbContext db,
        TimeProvider timeProvider,
        SchedulerMetrics metrics,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        using var activity = SchedulerMetrics.ActivitySource.StartActivity("CheckAvailability");
        var sw = Stopwatch.StartNew();
        var logger = loggerFactory.CreateLogger("CheckAvailability");

        try
        {
            if (dealershipId == Guid.Empty)
            {
                throw new BusinessRuleException("VALIDATION_FAILED", "dealershipId is required.");
            }

            if (serviceTypeId == Guid.Empty)
            {
                throw new BusinessRuleException("VALIDATION_FAILED", "serviceTypeId is required.");
            }

            if (startTimeUtc == default)
            {
                throw new BusinessRuleException("VALIDATION_FAILED", "startTimeUtc must be a valid ISO-8601 timestamp.");
            }

            BusinessHoursPolicy.ValidateTimestampWindow(startTimeUtc, timeProvider);

            var dealership = await SchedulingQueries.LoadDealershipWithResourcesAsync(db, dealershipId, cancellationToken)
                ?? throw new NotFoundException("DEALERSHIP_NOT_FOUND", $"Dealership '{dealershipId}' was not found.");

            var serviceType = await db.ServiceTypes
                .AsNoTracking()
                .FirstOrDefaultAsync(s => s.Id == serviceTypeId, cancellationToken)
                ?? throw new NotFoundException("SERVICE_TYPE_NOT_FOUND", $"Service type '{serviceTypeId}' was not found.");

            if (vehicleId.HasValue)
            {
                if (vehicleId.Value == Guid.Empty)
                {
                    throw new BusinessRuleException("VALIDATION_FAILED", "vehicleId must be a valid non-empty GUID when provided.");
                }

                var vehicleExists = await db.Vehicles
                    .AsNoTracking()
                    .AnyAsync(v => v.Id == vehicleId.Value, cancellationToken);

                if (!vehicleExists)
                {
                    throw new NotFoundException("VEHICLE_NOT_FOUND", $"Vehicle '{vehicleId.Value}' was not found.");
                }
            }

            var requestedSlot = TimeSlot.FromDuration(startTimeUtc, serviceType.DurationMinutes);
            var serviceTypeDto = new ServiceTypeSummaryDto(
                serviceType.Id,
                serviceType.Code,
                serviceType.Name,
                serviceType.DurationMinutes,
                serviceType.RequiredSkill,
                serviceType.RequiredBayType);

            var existingAppointments = await SchedulingQueries.LoadConfirmedAppointmentsWindowAsync(
                db,
                dealership.Id,
                vehicleId,
                requestedSlot,
                cancellationToken);

            var hoursCheck = BusinessHoursPolicy.EvaluateOperatingHours(dealership, requestedSlot);
            if (!hoursCheck.IsOpen)
            {
                var suggestions = hoursCheck.ErrorCode == "DEALERSHIP_CLOSED"
                    ? Array.Empty<TimeSlot>()
                    : SuggestedSlotFinder.FindNextAvailableSlots(
                        dealership,
                        serviceType,
                        requestedSlot.StartUtc,
                        vehicleId,
                        dealership.ServiceBays.ToList(),
                        dealership.Technicians.ToList(),
                        existingAppointments,
                        timeProvider);

                logger.LogInformation(
                    "Availability check unavailable due to {Reason} for DealershipId={DealershipId} ServiceType={ServiceTypeCode}",
                    hoursCheck.ErrorCode,
                    dealership.Id,
                    serviceType.Code);

                return Results.Ok(new AvailabilityCheckResponse(
                    IsAvailable: false,
                    UnavailabilityReason: hoursCheck.ErrorCode,
                    StartTimeUtc: requestedSlot.StartUtc,
                    EndTimeUtc: requestedSlot.EndUtc,
                    ServiceType: serviceTypeDto,
                    AvailableBays: Array.Empty<ServiceBaySummaryDto>(),
                    AvailableTechnicians: Array.Empty<TechnicianSummaryDto>(),
                    SuggestedSlots: suggestions.Select(s => new TimeSlotDto(s.StartUtc, s.EndUtc)).ToList()));
            }

            var match = ResourceMatcher.FindAvailableResources(
                dealership,
                requestedSlot,
                serviceType,
                vehicleId,
                dealership.ServiceBays,
                dealership.Technicians,
                existingAppointments);

            IReadOnlyList<TimeSlot> suggestedSlots = Array.Empty<TimeSlot>();
            if (!match.IsAvailable && match.IsSupportedAtDealership)
            {
                suggestedSlots = SuggestedSlotFinder.FindNextAvailableSlots(
                    dealership,
                    serviceType,
                    requestedSlot.StartUtc,
                    vehicleId,
                    dealership.ServiceBays.ToList(),
                    dealership.Technicians.ToList(),
                    existingAppointments,
                    timeProvider);
            }

            logger.LogInformation(
                "Availability check completed: IsAvailable={IsAvailable} Reason={Reason} DealershipId={DealershipId} ServiceType={ServiceTypeCode}",
                match.IsAvailable,
                match.GetUnavailabilityReason() ?? "NONE",
                dealership.Id,
                serviceType.Code);

            return Results.Ok(new AvailabilityCheckResponse(
                IsAvailable: match.IsAvailable,
                UnavailabilityReason: match.GetUnavailabilityReason(),
                StartTimeUtc: requestedSlot.StartUtc,
                EndTimeUtc: requestedSlot.EndUtc,
                ServiceType: serviceTypeDto,
                AvailableBays: match.AvailableBays
                    .Select(b => new ServiceBaySummaryDto(b.Id, b.BayNumber, b.BayType))
                    .ToList(),
                AvailableTechnicians: match.AvailableTechnicians
                    .Select(t => new TechnicianSummaryDto(
                        t.Id,
                        t.FullName,
                        t.Skills.Select(s => s.SkillCode).OrderBy(s => s).ToList()))
                    .ToList(),
                SuggestedSlots: suggestedSlots.Select(s => new TimeSlotDto(s.StartUtc, s.EndUtc)).ToList()));
        }
        finally
        {
            sw.Stop();
            metrics.RecordAvailabilityCheckDuration(sw.Elapsed.TotalMilliseconds);
        }
    }
}

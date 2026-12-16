using FluentValidation;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using ServiceScheduler.Api.Domain.Entities;
using ServiceScheduler.Api.Domain.Exceptions;
using ServiceScheduler.Api.Domain.Policies;
using ServiceScheduler.Api.Domain.ValueObjects;
using ServiceScheduler.Api.Features.Contracts;
using ServiceScheduler.Api.Infrastructure.Http;
using ServiceScheduler.Api.Infrastructure.Observability;
using ServiceScheduler.Api.Infrastructure.Persistence;

namespace ServiceScheduler.Api.Features.Appointments;

public sealed record CreateAppointmentRequest(
    Guid DealershipId,
    Guid CustomerId,
    Guid VehicleId,
    Guid ServiceTypeId,
    DateTimeOffset StartTimeUtc);

public sealed class CreateAppointmentRequestValidator : AbstractValidator<CreateAppointmentRequest>
{
    public CreateAppointmentRequestValidator()
    {
        RuleFor(x => x.DealershipId).NotEmpty();
        RuleFor(x => x.CustomerId).NotEmpty();
        RuleFor(x => x.VehicleId).NotEmpty();
        RuleFor(x => x.ServiceTypeId).NotEmpty();
        RuleFor(x => x.StartTimeUtc)
            .NotEqual(default(DateTimeOffset))
            .WithMessage("StartTimeUtc must be a valid ISO-8601 timestamp.");
    }
}

public static class BookAppointmentEndpoint
{
    public const string IdempotencyKeyHeader = "Idempotency-Key";
    public const string IdempotencyReplayedHeader = "Idempotency-Replayed";

    public static IEndpointRouteBuilder MapBookAppointment(this IEndpointRouteBuilder routes)
    {
        routes.MapPost("/api/v1/appointments", HandleAsync)
            .AddEndpointFilter<ValidationFilter<CreateAppointmentRequest>>()
            .WithTags("Appointments")
            .WithName("BookAppointment")
            .WithSummary("Book a resource-constrained service appointment")
            .WithDescription("Validates vehicle ownership, dealership capability, and local operating hours, acquires a deterministic dealership-day advisory lock, verifies real-time bay/technician/vehicle availability, and persists a confirmed appointment protected by PostgreSQL GiST exclusion constraints. Supports optional Idempotency-Key header.")
            .Produces<AppointmentResponse>(StatusCodes.Status201Created)
            .Produces<AppointmentResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        return routes;
    }

    private static async Task<IResult> HandleAsync(
        [FromBody] CreateAppointmentRequest request,
        [FromHeader(Name = IdempotencyKeyHeader)] string? rawIdempotencyKey,
        HttpContext httpContext,
        AppDbContext db,
        TimeProvider timeProvider,
        SchedulerMetrics metrics,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        using var activity = SchedulerMetrics.ActivitySource.StartActivity("BookAppointment");
        var logger = loggerFactory.CreateLogger("BookAppointment");

        if (!BookingKeyHelper.TryNormalizeIdempotencyKey(rawIdempotencyKey, out var idempotencyKey))
        {
            throw new BusinessRuleException(
                "INVALID_IDEMPOTENCY_KEY",
                $"Header '{IdempotencyKeyHeader}' must contain only printable non-whitespace ASCII characters and be at most {BookingKeyHelper.MaxIdempotencyKeyLength} characters.");
        }

        // Validate whole-minute precision, future window, and booking horizon BEFORE DB calls
        BusinessHoursPolicy.ValidateTimestampWindow(request.StartTimeUtc, timeProvider);

        var requestHash = idempotencyKey is not null
            ? BookingKeyHelper.ComputeCanonicalBookingHash(
                request.DealershipId,
                request.CustomerId,
                request.VehicleId,
                request.ServiceTypeId,
                request.StartTimeUtc)
            : null;

        // Fast-path idempotency lookup (outside lock)
        if (idempotencyKey is not null)
        {
            var replay = await TryResolveIdempotentReplayAsync(
                db, request.CustomerId, idempotencyKey, requestHash!, httpContext, cancellationToken);
            if (replay is not null)
            {
                return replay;
            }
        }

        // Phase 1 (Outside Lock): Validate entities, ownership, capability, and local business hours
        var dealership = await SchedulingQueries.LoadDealershipWithResourcesAsync(db, request.DealershipId, cancellationToken)
            ?? throw new NotFoundException("DEALERSHIP_NOT_FOUND", $"Dealership '{request.DealershipId}' was not found.");

        var customer = await db.Customers
            .AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == request.CustomerId, cancellationToken)
            ?? throw new NotFoundException("CUSTOMER_NOT_FOUND", $"Customer '{request.CustomerId}' was not found.");

        var vehicle = await db.Vehicles
            .AsNoTracking()
            .FirstOrDefaultAsync(v => v.Id == request.VehicleId, cancellationToken)
            ?? throw new NotFoundException("VEHICLE_NOT_FOUND", $"Vehicle '{request.VehicleId}' was not found.");

        if (vehicle.CustomerId != customer.Id)
        {
            throw new BusinessRuleException(
                "VEHICLE_OWNERSHIP_MISMATCH",
                "The specified vehicle does not belong to the specified customer.");
        }

        var serviceType = await db.ServiceTypes
            .AsNoTracking()
            .FirstOrDefaultAsync(s => s.Id == request.ServiceTypeId, cancellationToken)
            ?? throw new NotFoundException("SERVICE_TYPE_NOT_FOUND", $"Service type '{request.ServiceTypeId}' was not found.");

        var hasCapableBay = dealership.ServiceBays.Any(b =>
            b.IsActive && string.Equals(b.BayType, serviceType.RequiredBayType, StringComparison.OrdinalIgnoreCase));
        var hasCapableTech = dealership.Technicians.Any(t =>
            t.IsActive && t.Skills.Any(s => string.Equals(s.SkillCode, serviceType.RequiredSkill, StringComparison.OrdinalIgnoreCase)));

        if (!hasCapableBay || !hasCapableTech)
        {
            throw new UnprocessableDomainException(
                "SERVICE_NOT_SUPPORTED_AT_DEALERSHIP",
                $"Dealership '{dealership.Name}' does not have active resources capable of performing '{serviceType.Code}'.");
        }

        var requestedSlot = TimeSlot.FromDuration(request.StartTimeUtc, serviceType.DurationMinutes);
        BusinessHoursPolicy.ValidateForBooking(dealership, requestedSlot, timeProvider);

        var localDate = BusinessHoursPolicy.GetLocalDate(dealership, requestedSlot.StartUtc);
        var lockKey = BookingKeyHelper.ComputeDealershipDayLockKey(dealership.Id, localDate);

        // Phase 2 (Critical Section): Minimal-duration transaction with advisory lock + GiST guard
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            await db.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout = '5s';", cancellationToken);
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT pg_advisory_xact_lock({lockKey});",
                cancellationToken);

            // Re-check idempotency inside the lock to handle same-dealership concurrent retries cleanly
            if (idempotencyKey is not null)
            {
                var replayInsideLock = await TryResolveIdempotentReplayAsync(
                    db, request.CustomerId, idempotencyKey, requestHash!, httpContext, cancellationToken);
                if (replayInsideLock is not null)
                {
                    await transaction.RollbackAsync(cancellationToken);
                    return replayInsideLock;
                }
            }

            var existingAppointments = await SchedulingQueries.LoadConfirmedAppointmentsWindowAsync(
                db,
                dealership.Id,
                vehicle.Id,
                requestedSlot,
                cancellationToken);

            var match = ResourceMatcher.FindAvailableResources(
                dealership,
                requestedSlot,
                serviceType,
                vehicle.Id,
                dealership.ServiceBays,
                dealership.Technicians,
                existingAppointments);

            if (!match.IsAvailable)
            {
                // Release the advisory lock IMMEDIATELY before computing suggested slots in memory
                await transaction.RollbackAsync(cancellationToken);

                var reasonCode = match.GetUnavailabilityReason() ?? "RESOURCE_CONFLICT";
                var suggestions = SuggestedSlotFinder.FindNextAvailableSlots(
                    dealership,
                    serviceType,
                    requestedSlot.StartUtc,
                    vehicle.Id,
                    dealership.ServiceBays.ToList(),
                    dealership.Technicians.ToList(),
                    existingAppointments,
                    timeProvider);

                metrics.RecordBookingConflict(reasonCode.ToLowerInvariant());
                logger.LogWarning(
                    "Booking conflict ({Reason}) for DealershipId={DealershipId} ServiceType={ServiceTypeCode} VehicleId={VehicleId} StartUtc={StartUtc}",
                    reasonCode,
                    dealership.Id,
                    serviceType.Code,
                    vehicle.Id,
                    requestedSlot.StartUtc);

                throw new SlotUnavailableException(
                    reasonCode,
                    BuildConflictMessage(reasonCode, dealership.Name, requestedSlot),
                    suggestions);
            }

            var assignedBay = match.RecommendedBay!;
            var assignedTech = match.RecommendedTechnician!;
            var nowUtc = timeProvider.GetUtcNow();

            var appointment = new Appointment
            {
                Id = Guid.NewGuid(),
                DealershipId = dealership.Id,
                CustomerId = customer.Id,
                VehicleId = vehicle.Id,
                ServiceTypeId = serviceType.Id,
                ServiceBayId = assignedBay.Id,
                TechnicianId = assignedTech.Id,
                StartTimeUtc = requestedSlot.StartUtc,
                EndTimeUtc = requestedSlot.EndUtc,
                Status = AppointmentStatus.Confirmed,
                IdempotencyKey = idempotencyKey,
                IdempotencyRequestHash = requestHash,
                CreatedAtUtc = nowUtc
            };

            db.Appointments.Add(appointment);
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);

            metrics.RecordAppointmentCreated(serviceType.Code);

            // PII-free structured log (opaque IDs only — never log customer name/email/phone or VIN)
            logger.LogInformation(
                "Appointment confirmed: AppointmentId={AppointmentId} DealershipId={DealershipId} CustomerId={CustomerId} VehicleId={VehicleId} ServiceType={ServiceTypeCode} ServiceBayId={ServiceBayId} TechnicianId={TechnicianId} StartUtc={StartUtc} EndUtc={EndUtc}",
                appointment.Id,
                appointment.DealershipId,
                appointment.CustomerId,
                appointment.VehicleId,
                serviceType.Code,
                appointment.ServiceBayId,
                appointment.TechnicianId,
                appointment.StartTimeUtc,
                appointment.EndTimeUtc);

            var response = new AppointmentResponse(
                Id: appointment.Id,
                Status: appointment.Status.ToString(),
                StartTimeUtc: appointment.StartTimeUtc,
                EndTimeUtc: appointment.EndTimeUtc,
                CreatedAtUtc: appointment.CreatedAtUtc,
                CancelledAtUtc: appointment.CancelledAtUtc,
                Dealership: new DealershipSummaryDto(dealership.Id, dealership.Name, dealership.TimeZoneId),
                Customer: new CustomerSummaryDto(customer.Id, customer.FullName, customer.Email, customer.Phone),
                Vehicle: new VehicleSummaryDto(vehicle.Id, vehicle.Vin, vehicle.Make, vehicle.Model, vehicle.Year),
                ServiceType: new ServiceTypeSummaryDto(
                    serviceType.Id,
                    serviceType.Code,
                    serviceType.Name,
                    serviceType.DurationMinutes,
                    serviceType.RequiredSkill,
                    serviceType.RequiredBayType),
                ServiceBay: new ServiceBaySummaryDto(assignedBay.Id, assignedBay.BayNumber, assignedBay.BayType),
                Technician: new TechnicianSummaryDto(
                    assignedTech.Id,
                    assignedTech.FullName,
                    assignedTech.Skills.Select(s => s.SkillCode).OrderBy(s => s, StringComparer.Ordinal).ToList()));

            return Results.Created($"/api/v1/appointments/{appointment.Id}", response);
        }
        catch (DbUpdateException dbEx)
        {
            var pgEx = PostgresErrorMapper.FindPostgresException(dbEx);
            if (pgEx is not null &&
                pgEx.SqlState == PostgresErrorMapper.UniqueViolationSqlState &&
                string.Equals(pgEx.ConstraintName, AppointmentConstraints.CustomerIdempotencyKeyUniqueIndex, StringComparison.Ordinal) &&
                idempotencyKey is not null)
            {
                // CRITICAL: Roll back the aborted PostgreSQL transaction BEFORE re-querying (avoids SQLSTATE 25P02)
                await transaction.RollbackAsync(cancellationToken);
                db.ChangeTracker.Clear();

                var recovered = await TryResolveIdempotentReplayAsync(
                    db, request.CustomerId, idempotencyKey, requestHash!, httpContext, cancellationToken);
                if (recovered is not null)
                {
                    return recovered;
                }
            }

            await transaction.RollbackAsync(cancellationToken);
            throw;
        }
    }

    private static async Task<IResult?> TryResolveIdempotentReplayAsync(
        AppDbContext db,
        Guid customerId,
        string idempotencyKey,
        string expectedHash,
        HttpContext httpContext,
        CancellationToken cancellationToken)
    {
        var existing = await db.Appointments
            .AsNoTracking()
            .Where(a => a.CustomerId == customerId && a.IdempotencyKey == idempotencyKey)
            .Select(a => new { a.Id, a.IdempotencyRequestHash })
            .FirstOrDefaultAsync(cancellationToken);

        if (existing is null)
        {
            return null;
        }

        if (!string.Equals(existing.IdempotencyRequestHash, expectedHash, StringComparison.Ordinal))
        {
            throw new ConflictException(
                "IDEMPOTENCY_KEY_CONFLICT",
                "This Idempotency-Key was already used with a different booking payload.");
        }

        var response = await SchedulingQueries.LoadAppointmentResponseByIdAsync(db, existing.Id, cancellationToken);
        if (response is null)
        {
            return null;
        }

        httpContext.Response.Headers[IdempotencyReplayedHeader] = "true";
        httpContext.Response.Headers.Location = $"/api/v1/appointments/{response.Id}";
        return Results.Ok(response);
    }

    private static string BuildConflictMessage(string reasonCode, string dealershipName, TimeSlot slot) =>
        reasonCode switch
        {
            "VEHICLE_ALREADY_BOOKED" =>
                $"This vehicle already has a confirmed appointment overlapping {slot.StartUtc:O} - {slot.EndUtc:O}.",
            "NO_BAY_AVAILABLE" =>
                $"No compatible service bay is available at '{dealershipName}' for {slot.StartUtc:O} - {slot.EndUtc:O}.",
            "NO_TECHNICIAN_AVAILABLE" =>
                $"No qualified technician is available at '{dealershipName}' for {slot.StartUtc:O} - {slot.EndUtc:O}.",
            _ =>
                $"The requested time slot {slot.StartUtc:O} - {slot.EndUtc:O} is unavailable."
        };
}

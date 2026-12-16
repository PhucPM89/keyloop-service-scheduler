using Microsoft.EntityFrameworkCore;
using ServiceScheduler.Api.Domain.Entities;
using ServiceScheduler.Api.Domain.Exceptions;
using ServiceScheduler.Api.Features.Contracts;
using ServiceScheduler.Api.Infrastructure.Observability;
using ServiceScheduler.Api.Infrastructure.Persistence;

namespace ServiceScheduler.Api.Features.Appointments;

public static class CancelAppointmentEndpoint
{
    public static IEndpointRouteBuilder MapCancelAppointment(this IEndpointRouteBuilder routes)
    {
        routes.MapPost("/api/v1/appointments/{id:guid}/cancel", HandleAsync)
            .WithTags("Appointments")
            .WithName("CancelAppointment")
            .WithSummary("Cancel a future appointment (idempotent)")
            .WithDescription("Transitions a future Confirmed appointment to Cancelled, immediately freeing its ServiceBay, Technician, and Vehicle slots. Repeated calls are idempotent and preserve the original CancelledAtUtc timestamp.")
            .Produces<AppointmentResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        return routes;
    }

    private static async Task<IResult> HandleAsync(
        Guid id,
        AppDbContext db,
        TimeProvider timeProvider,
        SchedulerMetrics metrics,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        using var activity = SchedulerMetrics.ActivitySource.StartActivity("CancelAppointment");
        var logger = loggerFactory.CreateLogger("CancelAppointment");

        var appointment = await db.Appointments
            .AsSplitQuery()
            .Include(a => a.Dealership)
            .Include(a => a.Customer)
            .Include(a => a.Vehicle)
            .Include(a => a.ServiceType)
            .Include(a => a.ServiceBay)
            .Include(a => a.Technician)
                .ThenInclude(t => t.Skills)
            .FirstOrDefaultAsync(a => a.Id == id, cancellationToken)
            ?? throw new NotFoundException("APPOINTMENT_NOT_FOUND", $"Appointment '{id}' was not found.");

        // Idempotent replay: already cancelled -> return unchanged without overwriting CancelledAtUtc or double-counting metrics
        if (appointment.Status == AppointmentStatus.Cancelled)
        {
            return Results.Ok(SchedulingQueries.MapToResponse(appointment));
        }

        var nowUtc = timeProvider.GetUtcNow();
        if (appointment.StartTimeUtc <= nowUtc)
        {
            throw new ConflictException(
                "CANNOT_CANCEL_PAST_OR_STARTED_APPOINTMENT",
                "Cannot cancel an appointment that has already started or completed.");
        }

        appointment.Status = AppointmentStatus.Cancelled;
        appointment.CancelledAtUtc = nowUtc;

        await db.SaveChangesAsync(cancellationToken);
        metrics.RecordAppointmentCancelled();

        logger.LogInformation(
            "Appointment cancelled: AppointmentId={AppointmentId} DealershipId={DealershipId} ServiceBayId={ServiceBayId} TechnicianId={TechnicianId}",
            appointment.Id,
            appointment.DealershipId,
            appointment.ServiceBayId,
            appointment.TechnicianId);

        return Results.Ok(SchedulingQueries.MapToResponse(appointment));
    }
}

using ServiceScheduler.Api.Domain.Exceptions;
using ServiceScheduler.Api.Features.Contracts;
using ServiceScheduler.Api.Infrastructure.Persistence;

namespace ServiceScheduler.Api.Features.Appointments;

public static class GetAppointmentByIdEndpoint
{
    public static IEndpointRouteBuilder MapGetAppointmentById(this IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/v1/appointments/{id:guid}", HandleAsync)
            .WithTags("Appointments")
            .WithName("GetAppointmentById")
            .WithSummary("Get details of a specific appointment")
            .Produces<AppointmentResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound);

        return routes;
    }

    private static async Task<IResult> HandleAsync(
        Guid id,
        AppDbContext db,
        CancellationToken cancellationToken)
    {
        var response = await SchedulingQueries.LoadAppointmentResponseByIdAsync(db, id, cancellationToken)
            ?? throw new NotFoundException("APPOINTMENT_NOT_FOUND", $"Appointment '{id}' was not found.");

        return Results.Ok(response);
    }
}

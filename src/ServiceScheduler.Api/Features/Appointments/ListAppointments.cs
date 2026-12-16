using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using ServiceScheduler.Api.Domain.Entities;
using ServiceScheduler.Api.Domain.Exceptions;
using ServiceScheduler.Api.Domain.Policies;
using ServiceScheduler.Api.Features.Contracts;
using ServiceScheduler.Api.Infrastructure.Persistence;

namespace ServiceScheduler.Api.Features.Appointments;

public static class ListAppointmentsEndpoint
{
    public const int DefaultPageSize = 20;
    public const int MaxPageSize = 100;

    public static IEndpointRouteBuilder MapListAppointments(this IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/v1/appointments", HandleAsync)
            .WithTags("Appointments")
            .WithName("ListAppointments")
            .WithSummary("List appointments with filtering and deterministic pagination")
            .WithDescription("Filters appointments by optional dealershipId, date (evaluated in dealership local timezone when dealershipId is provided, otherwise UTC date), and status (Confirmed/Cancelled). Results are ordered deterministically by (StartTimeUtc, Id).")
            .Produces<PagedResponse<AppointmentResponse>>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound);

        return routes;
    }

    private static async Task<IResult> HandleAsync(
        [FromQuery] Guid? dealershipId,
        [FromQuery] DateOnly? date,
        [FromQuery] AppointmentStatus? status,
        [FromQuery] int? page,
        [FromQuery] int? pageSize,
        AppDbContext db,
        CancellationToken cancellationToken)
    {
        var currentPage = page ?? 1;
        var currentPageSize = pageSize ?? DefaultPageSize;

        if (currentPage < 1)
        {
            throw new BusinessRuleException("VALIDATION_FAILED", "page must be greater than or equal to 1.");
        }

        if (currentPageSize < 1 || currentPageSize > MaxPageSize)
        {
            throw new BusinessRuleException("VALIDATION_FAILED", $"pageSize must be between 1 and {MaxPageSize}.");
        }

        Dealership? dealership = null;
        if (dealershipId.HasValue)
        {
            if (dealershipId.Value == Guid.Empty)
            {
                throw new BusinessRuleException("VALIDATION_FAILED", "dealershipId must be a non-empty GUID when provided.");
            }

            dealership = await db.Dealerships
                .AsNoTracking()
                .FirstOrDefaultAsync(d => d.Id == dealershipId.Value, cancellationToken)
                ?? throw new NotFoundException("DEALERSHIP_NOT_FOUND", $"Dealership '{dealershipId.Value}' was not found.");
        }

        var baseQuery = db.Appointments
            .AsNoTracking()
            .AsSplitQuery()
            .Include(a => a.Dealership)
            .Include(a => a.Customer)
            .Include(a => a.Vehicle)
            .Include(a => a.ServiceType)
            .Include(a => a.ServiceBay)
            .Include(a => a.Technician)
                .ThenInclude(t => t.Skills)
            .AsQueryable();

        if (dealershipId.HasValue)
        {
            baseQuery = baseQuery.Where(a => a.DealershipId == dealershipId.Value);
        }

        if (status.HasValue)
        {
            baseQuery = baseQuery.Where(a => a.Status == status.Value);
        }

        // Branch 1: Dealership + Local Date -> safe 3-day UTC SQL window + exact DST-safe local-date filter
        if (date.HasValue && dealership is not null)
        {
            var lowerBoundUtc = new DateTimeOffset(date.Value.AddDays(-1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
            var upperBoundUtc = new DateTimeOffset(date.Value.AddDays(2).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

            var candidates = await baseQuery
                .Where(a => a.StartTimeUtc >= lowerBoundUtc && a.StartTimeUtc < upperBoundUtc)
                .OrderBy(a => a.StartTimeUtc)
                .ThenBy(a => a.Id)
                .ToListAsync(cancellationToken);

            var matching = candidates
                .Where(a => BusinessHoursPolicy.GetLocalDate(dealership, a.StartTimeUtc) == date.Value)
                .ToList();

            var totalCount = matching.Count;
            var totalPages = totalCount == 0 ? 0 : (int)Math.Ceiling(totalCount / (double)currentPageSize);
            var pagedItems = matching
                .Skip((currentPage - 1) * currentPageSize)
                .Take(currentPageSize)
                .Select(SchedulingQueries.MapToResponse)
                .ToList();

            return Results.Ok(new PagedResponse<AppointmentResponse>(
                pagedItems, currentPage, currentPageSize, totalCount, totalPages));
        }

        // Branch 2: Pure SQL filtering & pagination (never loads unbounded history into memory)
        if (date.HasValue)
        {
            var utcStart = new DateTimeOffset(date.Value.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
            var utcEnd = utcStart.AddDays(1);
            baseQuery = baseQuery.Where(a => a.StartTimeUtc >= utcStart && a.StartTimeUtc < utcEnd);
        }

        var sqlTotalCount = await baseQuery.CountAsync(cancellationToken);
        var sqlTotalPages = sqlTotalCount == 0 ? 0 : (int)Math.Ceiling(sqlTotalCount / (double)currentPageSize);

        var items = await baseQuery
            .OrderBy(a => a.StartTimeUtc)
            .ThenBy(a => a.Id)
            .Skip((currentPage - 1) * currentPageSize)
            .Take(currentPageSize)
            .ToListAsync(cancellationToken);

        return Results.Ok(new PagedResponse<AppointmentResponse>(
            items.Select(SchedulingQueries.MapToResponse).ToList(),
            currentPage,
            currentPageSize,
            sqlTotalCount,
            sqlTotalPages));
    }
}

using Microsoft.EntityFrameworkCore;
using ServiceScheduler.Api.Features.Contracts;
using ServiceScheduler.Api.Infrastructure.Persistence;

namespace ServiceScheduler.Api.Features.ReferenceData;

public sealed record ReferenceDataResponse(
    IReadOnlyList<DealershipReferenceDto> Dealerships,
    IReadOnlyList<CustomerReferenceDto> Customers,
    IReadOnlyList<ServiceTypeSummaryDto> ServiceTypes);

public sealed record DealershipReferenceDto(
    Guid Id,
    string Name,
    string TimeZoneId,
    IReadOnlyList<OperatingHourDto> OperatingHours,
    IReadOnlyList<ServiceBaySummaryDto> ServiceBays,
    IReadOnlyList<TechnicianSummaryDto> Technicians);

public sealed record CustomerReferenceDto(
    Guid Id,
    string FullName,
    string Email,
    string Phone,
    IReadOnlyList<VehicleSummaryDto> Vehicles);

public static class GetReferenceDataEndpoint
{
    public static IEndpointRouteBuilder MapGetReferenceData(this IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/v1/reference-data", HandleAsync)
            .WithTags("Reference Data")
            .WithName("GetReferenceData")
            .WithSummary("Get seeded dealerships, bays, technicians, customers, vehicles, and service types")
            .WithDescription("Helper endpoint exposing seeded reference IDs so reviewers can immediately test availability and booking flows via Swagger or cURL.")
            .Produces<ReferenceDataResponse>(StatusCodes.Status200OK);

        return routes;
    }

    private static async Task<IResult> HandleAsync(
        AppDbContext db,
        CancellationToken cancellationToken)
    {
        var dealerships = await db.Dealerships
            .AsNoTracking()
            .AsSplitQuery()
            .Include(d => d.OperatingHours)
            .Include(d => d.ServiceBays)
            .Include(d => d.Technicians)
                .ThenInclude(t => t.Skills)
            .OrderBy(d => d.Name)
            .ToListAsync(cancellationToken);

        var customers = await db.Customers
            .AsNoTracking()
            .Include(c => c.Vehicles)
            .OrderBy(c => c.FullName)
            .ToListAsync(cancellationToken);

        var serviceTypes = await db.ServiceTypes
            .AsNoTracking()
            .OrderBy(s => s.Code)
            .ToListAsync(cancellationToken);

        var response = new ReferenceDataResponse(
            Dealerships: dealerships.Select(d => new DealershipReferenceDto(
                d.Id,
                d.Name,
                d.TimeZoneId,
                d.OperatingHours
                    .OrderBy(h => h.DayOfWeek)
                    .Select(h => new OperatingHourDto(
                        h.DayOfWeek.ToString(),
                        h.OpenTime?.ToString("HH:mm"),
                        h.CloseTime?.ToString("HH:mm"),
                        h.IsClosed))
                    .ToList(),
                d.ServiceBays
                    .Where(b => b.IsActive)
                    .OrderBy(b => b.BayNumber)
                    .Select(b => new ServiceBaySummaryDto(b.Id, b.BayNumber, b.BayType))
                    .ToList(),
                d.Technicians
                    .Where(t => t.IsActive)
                    .OrderBy(t => t.FullName)
                    .Select(t => new TechnicianSummaryDto(
                        t.Id,
                        t.FullName,
                        t.Skills.Select(s => s.SkillCode).OrderBy(s => s).ToList()))
                    .ToList())).ToList(),
            Customers: customers.Select(c => new CustomerReferenceDto(
                c.Id,
                c.FullName,
                c.Email,
                c.Phone,
                c.Vehicles
                    .OrderBy(v => v.Make)
                    .ThenBy(v => v.Model)
                    .Select(v => new VehicleSummaryDto(v.Id, v.Vin, v.Make, v.Model, v.Year))
                    .ToList())).ToList(),
            ServiceTypes: serviceTypes.Select(s => new ServiceTypeSummaryDto(
                s.Id,
                s.Code,
                s.Name,
                s.DurationMinutes,
                s.RequiredSkill,
                s.RequiredBayType)).ToList());

        return Results.Ok(response);
    }
}

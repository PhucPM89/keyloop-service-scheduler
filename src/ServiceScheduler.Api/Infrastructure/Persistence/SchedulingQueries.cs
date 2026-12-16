using Microsoft.EntityFrameworkCore;
using ServiceScheduler.Api.Domain.Entities;
using ServiceScheduler.Api.Domain.ValueObjects;
using ServiceScheduler.Api.Features.Contracts;

namespace ServiceScheduler.Api.Infrastructure.Persistence;

public static class SchedulingQueries
{
    public static Task<Dealership?> LoadDealershipWithResourcesAsync(
        AppDbContext db,
        Guid dealershipId,
        CancellationToken cancellationToken)
    {
        return db.Dealerships
            .AsNoTracking()
            .AsSplitQuery()
            .Include(d => d.OperatingHours)
            .Include(d => d.ServiceBays)
            .Include(d => d.Technicians)
                .ThenInclude(t => t.Skills)
            .FirstOrDefaultAsync(d => d.Id == dealershipId, cancellationToken);
    }

    /// <summary>
    /// Loads confirmed appointments within a safe +/- 24-hour UTC window around the requested slot.
    /// Uses separate LINQ branches so PostgreSQL gets a crisp single-index scan when vehicleId is absent.
    /// </summary>
    public static Task<List<Appointment>> LoadConfirmedAppointmentsWindowAsync(
        AppDbContext db,
        Guid dealershipId,
        Guid? vehicleId,
        TimeSlot requestedSlot,
        CancellationToken cancellationToken)
    {
        var windowStartUtc = requestedSlot.StartUtc.AddHours(-24);
        var windowEndUtc = requestedSlot.EndUtc.AddHours(24);

        var query = db.Appointments
            .AsNoTracking()
            .Where(a => a.Status == AppointmentStatus.Confirmed &&
                        a.StartTimeUtc < windowEndUtc &&
                        a.EndTimeUtc > windowStartUtc);

        query = vehicleId.HasValue
            ? query.Where(a => a.DealershipId == dealershipId || a.VehicleId == vehicleId.Value)
            : query.Where(a => a.DealershipId == dealershipId);

        return query.ToListAsync(cancellationToken);
    }

    public static async Task<AppointmentResponse?> LoadAppointmentResponseByIdAsync(
        AppDbContext db,
        Guid appointmentId,
        CancellationToken cancellationToken)
    {
        var appointment = await db.Appointments
            .AsNoTracking()
            .AsSplitQuery()
            .Include(a => a.Dealership)
            .Include(a => a.Customer)
            .Include(a => a.Vehicle)
            .Include(a => a.ServiceType)
            .Include(a => a.ServiceBay)
            .Include(a => a.Technician)
                .ThenInclude(t => t.Skills)
            .FirstOrDefaultAsync(a => a.Id == appointmentId, cancellationToken);

        return appointment is null ? null : MapToResponse(appointment);
    }

    public static AppointmentResponse MapToResponse(Appointment a) =>
        new(
            Id: a.Id,
            Status: a.Status.ToString(),
            StartTimeUtc: a.StartTimeUtc,
            EndTimeUtc: a.EndTimeUtc,
            CreatedAtUtc: a.CreatedAtUtc,
            CancelledAtUtc: a.CancelledAtUtc,
            Dealership: new DealershipSummaryDto(a.Dealership.Id, a.Dealership.Name, a.Dealership.TimeZoneId),
            Customer: new CustomerSummaryDto(a.Customer.Id, a.Customer.FullName, a.Customer.Email, a.Customer.Phone),
            Vehicle: new VehicleSummaryDto(a.Vehicle.Id, a.Vehicle.Vin, a.Vehicle.Make, a.Vehicle.Model, a.Vehicle.Year),
            ServiceType: new ServiceTypeSummaryDto(
                a.ServiceType.Id,
                a.ServiceType.Code,
                a.ServiceType.Name,
                a.ServiceType.DurationMinutes,
                a.ServiceType.RequiredSkill,
                a.ServiceType.RequiredBayType),
            ServiceBay: new ServiceBaySummaryDto(a.ServiceBay.Id, a.ServiceBay.BayNumber, a.ServiceBay.BayType),
            Technician: new TechnicianSummaryDto(
                a.Technician.Id,
                a.Technician.FullName,
                a.Technician.Skills.Select(s => s.SkillCode).OrderBy(s => s, StringComparer.Ordinal).ToList()));
}

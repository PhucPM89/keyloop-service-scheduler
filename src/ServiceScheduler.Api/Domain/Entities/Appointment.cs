namespace ServiceScheduler.Api.Domain.Entities;

public enum AppointmentStatus
{
    Confirmed = 1,
    Cancelled = 2
}

public class Appointment
{
    public Guid Id { get; set; }
    public Guid DealershipId { get; set; }
    public Guid CustomerId { get; set; }
    public Guid VehicleId { get; set; }
    public Guid ServiceTypeId { get; set; }
    public Guid ServiceBayId { get; set; }
    public Guid TechnicianId { get; set; }

    public DateTimeOffset StartTimeUtc { get; set; }
    public DateTimeOffset EndTimeUtc { get; set; }
    public AppointmentStatus Status { get; set; } = AppointmentStatus.Confirmed;

    public string? IdempotencyKey { get; set; }
    public string? IdempotencyRequestHash { get; set; }

    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset? CancelledAtUtc { get; set; }

    public Dealership Dealership { get; set; } = null!;
    public Customer Customer { get; set; } = null!;
    public Vehicle Vehicle { get; set; } = null!;
    public ServiceType ServiceType { get; set; } = null!;
    public ServiceBay ServiceBay { get; set; } = null!;
    public Technician Technician { get; set; } = null!;
}

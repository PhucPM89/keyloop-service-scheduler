namespace ServiceScheduler.Api.Domain.Entities;

public class Dealership
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string TimeZoneId { get; set; } = "UTC";

    public ICollection<DealershipOperatingHour> OperatingHours { get; set; } = new List<DealershipOperatingHour>();
    public ICollection<ServiceBay> ServiceBays { get; set; } = new List<ServiceBay>();
    public ICollection<Technician> Technicians { get; set; } = new List<Technician>();
    public ICollection<Appointment> Appointments { get; set; } = new List<Appointment>();
}

public class DealershipOperatingHour
{
    public Guid DealershipId { get; set; }
    public DayOfWeek DayOfWeek { get; set; }
    public TimeOnly? OpenTime { get; set; }
    public TimeOnly? CloseTime { get; set; }
    public bool IsClosed { get; set; }

    public Dealership Dealership { get; set; } = null!;
}

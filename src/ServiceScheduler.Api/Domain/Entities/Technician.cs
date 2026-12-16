namespace ServiceScheduler.Api.Domain.Entities;

public class Technician
{
    public Guid Id { get; set; }
    public Guid DealershipId { get; set; }
    public string FullName { get; set; } = string.Empty;
    public bool IsActive { get; set; } = true;

    public Dealership Dealership { get; set; } = null!;
    public ICollection<TechnicianSkill> Skills { get; set; } = new List<TechnicianSkill>();
    public ICollection<Appointment> Appointments { get; set; } = new List<Appointment>();
}

public class TechnicianSkill
{
    public Guid TechnicianId { get; set; }
    public string SkillCode { get; set; } = string.Empty;

    public Technician Technician { get; set; } = null!;
}

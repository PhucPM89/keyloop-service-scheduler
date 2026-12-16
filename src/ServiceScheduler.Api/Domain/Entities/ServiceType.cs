namespace ServiceScheduler.Api.Domain.Entities;

public class ServiceType
{
    public Guid Id { get; set; }
    public string Code { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public int DurationMinutes { get; set; }
    public string RequiredSkill { get; set; } = string.Empty;
    public string RequiredBayType { get; set; } = string.Empty;
}

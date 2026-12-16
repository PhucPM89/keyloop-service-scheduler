namespace ServiceScheduler.Api.Features.Contracts;

public sealed record TimeSlotDto(DateTimeOffset StartTimeUtc, DateTimeOffset EndTimeUtc);

public sealed record DealershipSummaryDto(Guid Id, string Name, string TimeZoneId);
public sealed record OperatingHourDto(string DayOfWeek, string? OpenTime, string? CloseTime, bool IsClosed);
public sealed record CustomerSummaryDto(Guid Id, string FullName, string Email, string Phone);
public sealed record VehicleSummaryDto(Guid Id, string Vin, string Make, string Model, int Year);
public sealed record ServiceTypeSummaryDto(Guid Id, string Code, string Name, int DurationMinutes, string RequiredSkill, string RequiredBayType);
public sealed record ServiceBaySummaryDto(Guid Id, string BayNumber, string BayType);
public sealed record TechnicianSummaryDto(Guid Id, string FullName, IReadOnlyList<string> Skills);

public sealed record AppointmentResponse(
    Guid Id,
    string Status,
    DateTimeOffset StartTimeUtc,
    DateTimeOffset EndTimeUtc,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset? CancelledAtUtc,
    DealershipSummaryDto Dealership,
    CustomerSummaryDto Customer,
    VehicleSummaryDto Vehicle,
    ServiceTypeSummaryDto ServiceType,
    ServiceBaySummaryDto ServiceBay,
    TechnicianSummaryDto Technician);

public sealed record PagedResponse<T>(
    IReadOnlyList<T> Items,
    int Page,
    int PageSize,
    int TotalCount,
    int TotalPages);

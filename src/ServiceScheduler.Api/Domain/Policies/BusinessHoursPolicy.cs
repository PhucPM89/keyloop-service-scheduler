using ServiceScheduler.Api.Domain.Entities;
using ServiceScheduler.Api.Domain.Exceptions;
using ServiceScheduler.Api.Domain.ValueObjects;

namespace ServiceScheduler.Api.Domain.Policies;

public sealed record OperatingHoursCheckResult(
    bool IsOpen,
    string? ErrorCode,
    string? Message);

public static class BusinessHoursPolicy
{
    public const int MaxBookingHorizonDays = 90;

    public static void ValidateTimestampWindow(DateTimeOffset startTimeUtc, TimeProvider timeProvider)
    {
        if (!TimeSlot.IsWholeMinute(startTimeUtc))
        {
            throw new BusinessRuleException(
                "START_TIME_MUST_BE_WHOLE_MINUTE",
                "StartTimeUtc must be aligned to whole minutes (seconds and sub-seconds must be zero).");
        }

        var normalizedStart = startTimeUtc.ToUniversalTime();
        var nowUtc = timeProvider.GetUtcNow();

        if (normalizedStart <= nowUtc)
        {
            throw new BusinessRuleException(
                "APPOINTMENT_IN_PAST",
                $"Requested start time ({normalizedStart:O}) must be in the future (current UTC time: {nowUtc:O}).");
        }

        var maxAllowedUtc = nowUtc.AddDays(MaxBookingHorizonDays);
        if (normalizedStart > maxAllowedUtc)
        {
            throw new BusinessRuleException(
                "MAX_BOOKING_HORIZON_EXCEEDED",
                $"Appointments cannot be booked more than {MaxBookingHorizonDays} days in advance.");
        }
    }

    public static OperatingHoursCheckResult EvaluateOperatingHours(Dealership dealership, TimeSlot slot)
    {
        var tz = ResolveTimeZone(dealership.TimeZoneId);
        var localStart = TimeZoneInfo.ConvertTime(slot.StartUtc, tz);
        var localEnd = TimeZoneInfo.ConvertTime(slot.EndUtc, tz);

        var startDate = DateOnly.FromDateTime(localStart.DateTime);
        var endDate = DateOnly.FromDateTime(localEnd.DateTime);
        var startTime = TimeOnly.FromDateTime(localStart.DateTime);
        var endTime = TimeOnly.FromDateTime(localEnd.DateTime);

        var operatingHour = dealership.OperatingHours
            .FirstOrDefault(h => h.DayOfWeek == localStart.DayOfWeek);

        if (operatingHour is null || operatingHour.IsClosed ||
            operatingHour.OpenTime is null || operatingHour.CloseTime is null)
        {
            return new OperatingHoursCheckResult(
                false,
                "DEALERSHIP_CLOSED",
                $"Dealership '{dealership.Name}' is closed on {localStart.DayOfWeek} ({startDate:yyyy-MM-dd}).");
        }

        if (startDate != endDate ||
            startTime < operatingHour.OpenTime.Value ||
            endTime > operatingHour.CloseTime.Value)
        {
            return new OperatingHoursCheckResult(
                false,
                "OUTSIDE_BUSINESS_HOURS",
                $"Appointment ({startTime:HH:mm}-{endTime:HH:mm} {dealership.TimeZoneId}) falls outside dealership '{dealership.Name}' operating hours ({operatingHour.OpenTime.Value:HH:mm}-{operatingHour.CloseTime.Value:HH:mm}).");
        }

        return new OperatingHoursCheckResult(true, null, null);
    }

    public static void ValidateForBooking(Dealership dealership, TimeSlot slot, TimeProvider timeProvider)
    {
        ValidateTimestampWindow(slot.StartUtc, timeProvider);

        var hoursCheck = EvaluateOperatingHours(dealership, slot);
        if (!hoursCheck.IsOpen)
        {
            throw new BusinessRuleException(hoursCheck.ErrorCode!, hoursCheck.Message!);
        }
    }

    public static DateOnly GetLocalDate(Dealership dealership, DateTimeOffset utcTime)
    {
        var tz = ResolveTimeZone(dealership.TimeZoneId);
        var local = TimeZoneInfo.ConvertTime(utcTime.ToUniversalTime(), tz);
        return DateOnly.FromDateTime(local.DateTime);
    }

    public static TimeZoneInfo ResolveTimeZone(string timeZoneId)
    {
        if (string.IsNullOrWhiteSpace(timeZoneId))
        {
            throw new InvalidOperationException("Dealership TimeZoneId cannot be null or empty.");
        }

        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);
        }
        catch (TimeZoneNotFoundException ex)
        {
            throw new InvalidOperationException(
                $"Invalid dealership TimeZoneId '{timeZoneId}'. Refusing to silently fall back to UTC.", ex);
        }
    }
}

using System.Diagnostics;
using System.Text.Json;
using FluentValidation;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using ServiceScheduler.Api.Domain.Exceptions;
using ServiceScheduler.Api.Features.Contracts;
using ServiceScheduler.Api.Infrastructure.Observability;
using ServiceScheduler.Api.Infrastructure.Persistence;

namespace ServiceScheduler.Api.Infrastructure.Http;

public static class PostgresErrorMapper
{
    public const string ExclusionViolationSqlState = "23P01";
    public const string UniqueViolationSqlState = "23505";
    public const string LockNotAvailableSqlState = "55P03";

    public static PostgresException? FindPostgresException(Exception exception)
    {
        if (exception is PostgresException pg)
        {
            return pg;
        }

        if (exception is DbUpdateException dbEx && dbEx.InnerException is PostgresException innerPg)
        {
            return innerPg;
        }

        return null;
    }

    public static (string ErrorCode, string Detail) MapExclusionConstraint(string? constraintName) =>
        constraintName switch
        {
            AppointmentConstraints.ServiceBayTimeExclusion => (
                "NO_BAY_AVAILABLE",
                "The selected service bay was concurrently booked for an overlapping time window."),
            AppointmentConstraints.TechnicianTimeExclusion => (
                "NO_TECHNICIAN_AVAILABLE",
                "The selected technician was concurrently assigned to an overlapping appointment."),
            AppointmentConstraints.VehicleTimeExclusion => (
                "VEHICLE_ALREADY_BOOKED",
                "This vehicle already has a confirmed appointment overlapping the requested time."),
            _ => (
                "RESOURCE_CONFLICT",
                "A concurrent booking conflict occurred at the database level. Please retry.")
        };
}

public sealed class GlobalExceptionHandler : IExceptionHandler
{
    private readonly ILogger<GlobalExceptionHandler> _logger;
    private readonly SchedulerMetrics _metrics;

    public GlobalExceptionHandler(
        ILogger<GlobalExceptionHandler> logger,
        SchedulerMetrics metrics)
    {
        _logger = logger;
        _metrics = metrics;
    }

    public async ValueTask<bool> TryHandleAsync(
        HttpContext httpContext,
        Exception exception,
        CancellationToken cancellationToken)
    {
        var traceId = Activity.Current?.Id ?? httpContext.TraceIdentifier;
        var correlationId = httpContext.Items[CorrelationIdMiddleware.HeaderName]?.ToString();

        ProblemDetails problem;

        switch (exception)
        {
            case ValidationException validationEx:
                var errors = validationEx.Errors
                    .GroupBy(e => e.PropertyName)
                    .ToDictionary(
                        g => g.Key,
                        g => g.Select(e => e.ErrorMessage).Distinct().ToArray());

                problem = new ProblemDetails
                {
                    Status = StatusCodes.Status400BadRequest,
                    Title = "Validation Failed",
                    Detail = "One or more request parameters failed validation."
                };
                problem.Extensions["errorCode"] = "VALIDATION_FAILED";
                problem.Extensions["errors"] = errors;
                break;

            case BadHttpRequestException badReqEx:
                problem = new ProblemDetails
                {
                    Status = StatusCodes.Status400BadRequest,
                    Title = "Invalid Request Payload",
                    Detail = badReqEx.Message
                };
                problem.Extensions["errorCode"] = "INVALID_REQUEST_PAYLOAD";
                break;

            case JsonException:
                problem = new ProblemDetails
                {
                    Status = StatusCodes.Status400BadRequest,
                    Title = "Invalid JSON",
                    Detail = "The request body contains malformed JSON."
                };
                problem.Extensions["errorCode"] = "INVALID_REQUEST_PAYLOAD";
                break;

            case SlotUnavailableException slotEx:
                problem = new ProblemDetails
                {
                    Status = slotEx.StatusCode,
                    Title = "Scheduling Conflict",
                    Detail = slotEx.Message
                };
                problem.Extensions["errorCode"] = slotEx.ErrorCode;
                problem.Extensions["suggestedSlots"] = slotEx.SuggestedSlots
                    .Select(s => new TimeSlotDto(s.StartUtc, s.EndUtc))
                    .ToList();
                break;

            case DomainException domainEx:
                problem = new ProblemDetails
                {
                    Status = domainEx.StatusCode,
                    Title = GetTitleForStatus(domainEx.StatusCode),
                    Detail = domainEx.Message
                };
                problem.Extensions["errorCode"] = domainEx.ErrorCode;
                break;

            default:
                var pgEx = PostgresErrorMapper.FindPostgresException(exception);
                if (pgEx is not null && pgEx.SqlState == PostgresErrorMapper.LockNotAvailableSqlState)
                {
                    httpContext.Response.Headers.RetryAfter = "2";
                    _metrics.RecordBookingConflict("lock_timeout");
                    _logger.LogWarning(
                        "Database lock timeout encountered on {Path} (TraceId={TraceId})",
                        httpContext.Request.Path,
                        traceId);

                    problem = new ProblemDetails
                    {
                        Status = StatusCodes.Status503ServiceUnavailable,
                        Title = "Scheduler Temporarily Busy",
                        Detail = "The scheduler could not acquire a booking lock within the timeout window. Please retry shortly."
                    };
                    problem.Extensions["errorCode"] = "SCHEDULER_BUSY";
                }
                else if (pgEx is not null && pgEx.SqlState == PostgresErrorMapper.ExclusionViolationSqlState)
                {
                    var (errorCode, detail) = PostgresErrorMapper.MapExclusionConstraint(pgEx.ConstraintName);
                    _metrics.RecordBookingConflict(errorCode.ToLowerInvariant());
                    _logger.LogWarning(
                        "PostgreSQL GiST exclusion constraint '{Constraint}' prevented double-booking on {Path}",
                        pgEx.ConstraintName,
                        httpContext.Request.Path);

                    problem = new ProblemDetails
                    {
                        Status = StatusCodes.Status409Conflict,
                        Title = "Scheduling Conflict",
                        Detail = detail
                    };
                    problem.Extensions["errorCode"] = errorCode;
                }
                else
                {
                    _logger.LogError(
                        exception,
                        "Unhandled exception processing {Method} {Path} (TraceId={TraceId})",
                        httpContext.Request.Method,
                        httpContext.Request.Path,
                        traceId);

                    problem = new ProblemDetails
                    {
                        Status = StatusCodes.Status500InternalServerError,
                        Title = "Internal Server Error",
                        Detail = "An unexpected error occurred while processing the request."
                    };
                    problem.Extensions["errorCode"] = "INTERNAL_ERROR";
                }
                break;
        }

        problem.Instance = httpContext.Request.Path;
        problem.Extensions["traceId"] = traceId;
        if (!string.IsNullOrEmpty(correlationId))
        {
            problem.Extensions["correlationId"] = correlationId;
        }

        httpContext.Response.StatusCode = problem.Status ?? StatusCodes.Status500InternalServerError;
        httpContext.Response.ContentType = "application/problem+json";
        await httpContext.Response.WriteAsJsonAsync(problem, cancellationToken);
        return true;
    }

    private static string GetTitleForStatus(int statusCode) =>
        statusCode switch
        {
            StatusCodes.Status400BadRequest => "Bad Request",
            StatusCodes.Status404NotFound => "Resource Not Found",
            StatusCodes.Status409Conflict => "Conflict",
            StatusCodes.Status422UnprocessableEntity => "Unprocessable Entity",
            _ => "Request Error"
        };
}

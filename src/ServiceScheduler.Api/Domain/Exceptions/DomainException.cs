using Microsoft.AspNetCore.Http;
using ServiceScheduler.Api.Domain.ValueObjects;

namespace ServiceScheduler.Api.Domain.Exceptions;

public abstract class DomainException : Exception
{
    public string ErrorCode { get; }
    public int StatusCode { get; }

    protected DomainException(string errorCode, string message, int statusCode)
        : base(message)
    {
        ErrorCode = errorCode;
        StatusCode = statusCode;
    }
}

public sealed class NotFoundException : DomainException
{
    public NotFoundException(string errorCode, string message)
        : base(errorCode, message, StatusCodes.Status404NotFound)
    {
    }
}

public sealed class BusinessRuleException : DomainException
{
    public BusinessRuleException(string errorCode, string message)
        : base(errorCode, message, StatusCodes.Status400BadRequest)
    {
    }
}

public sealed class UnprocessableDomainException : DomainException
{
    public UnprocessableDomainException(string errorCode, string message)
        : base(errorCode, message, StatusCodes.Status422UnprocessableEntity)
    {
    }
}

public sealed class ConflictException : DomainException
{
    public ConflictException(string errorCode, string message)
        : base(errorCode, message, StatusCodes.Status409Conflict)
    {
    }
}

public sealed class SlotUnavailableException : DomainException
{
    public IReadOnlyList<TimeSlot> SuggestedSlots { get; }

    public SlotUnavailableException(
        string errorCode,
        string message,
        IReadOnlyList<TimeSlot>? suggestedSlots = null)
        : base(errorCode, message, StatusCodes.Status409Conflict)
    {
        SuggestedSlots = suggestedSlots ?? Array.Empty<TimeSlot>();
    }
}

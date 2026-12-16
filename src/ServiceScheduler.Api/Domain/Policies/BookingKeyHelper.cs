using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace ServiceScheduler.Api.Domain.Policies;

public static partial class BookingKeyHelper
{
    public const int MaxIdempotencyKeyLength = 128;
    public const int MaxCorrelationIdLength = 64;

    /// <summary>
    /// Computes a deterministic, process-independent 64-bit PostgreSQL advisory lock key
    /// scoped to a dealership and its local calendar date.
    /// Avoids .NET string.GetHashCode() which is randomized per process.
    /// </summary>
    public static long ComputeDealershipDayLockKey(Guid dealershipId, DateOnly localDate)
    {
        var input = $"service-scheduler:booking:v1:{dealershipId:N}:{localDate:yyyy-MM-dd}";
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes(input), hash);
        return BinaryPrimitives.ReadInt64BigEndian(hash);
    }

    /// <summary>
    /// Computes a canonical SHA-256 hash of a booking request normalized to UTC.
    /// Equivalent timestamps with different offsets (e.g. Z vs +07:00) produce the same hash.
    /// </summary>
    public static string ComputeCanonicalBookingHash(
        Guid dealershipId,
        Guid customerId,
        Guid vehicleId,
        Guid serviceTypeId,
        DateTimeOffset startTimeUtc)
    {
        var canonical = $"{dealershipId:N}|{customerId:N}|{vehicleId:N}|{serviceTypeId:N}|{startTimeUtc.ToUniversalTime():O}";
        var hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
        return Convert.ToHexString(hashBytes);
    }

    public static bool TryNormalizeIdempotencyKey(string? rawHeader, out string? normalizedKey)
    {
        if (string.IsNullOrWhiteSpace(rawHeader))
        {
            normalizedKey = null;
            return true;
        }

        var trimmed = rawHeader.Trim();
        if (trimmed.Length > MaxIdempotencyKeyLength || !SafeIdempotencyKeyRegex().IsMatch(trimmed))
        {
            normalizedKey = null;
            return false;
        }

        normalizedKey = trimmed;
        return true;
    }

    public static string SanitizeOrCreateCorrelationId(string? rawHeader)
    {
        if (!string.IsNullOrWhiteSpace(rawHeader))
        {
            var trimmed = rawHeader.Trim();
            if (trimmed.Length <= MaxCorrelationIdLength && SafeCorrelationIdRegex().IsMatch(trimmed))
            {
                return trimmed;
            }
        }

        return Guid.NewGuid().ToString("N");
    }

    [GeneratedRegex(@"^[\x21-\x7E]+$", RegexOptions.Compiled)]
    private static partial Regex SafeIdempotencyKeyRegex();

    [GeneratedRegex(@"^[a-zA-Z0-9._-]+$", RegexOptions.Compiled)]
    private static partial Regex SafeCorrelationIdRegex();
}

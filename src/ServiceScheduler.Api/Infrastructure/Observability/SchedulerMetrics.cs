using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace ServiceScheduler.Api.Infrastructure.Observability;

public sealed class SchedulerMetrics
{
    public const string MeterName = "ServiceScheduler.Api";
    public const string ActivitySourceName = "ServiceScheduler.Api";

    public static readonly ActivitySource ActivitySource = new(ActivitySourceName);

    private readonly Counter<long> _appointmentsCreated;
    private readonly Counter<long> _appointmentsConflicts;
    private readonly Counter<long> _appointmentsCancelled;
    private readonly Histogram<double> _availabilityCheckDurationMs;

    public SchedulerMetrics(IMeterFactory meterFactory)
    {
        var meter = meterFactory.Create(MeterName);

        // OTel naming convention: dot-separated lowercase without _total suffix.
        // Prometheus exporter converts dots to underscores and appends _total automatically.
        _appointmentsCreated = meter.CreateCounter<long>(
            name: "scheduler.appointments.created",
            unit: "{appointment}",
            description: "Total number of confirmed service appointments created.");

        _appointmentsConflicts = meter.CreateCounter<long>(
            name: "scheduler.appointments.conflicts",
            unit: "{conflict}",
            description: "Total number of appointment booking conflicts by reason.");

        _appointmentsCancelled = meter.CreateCounter<long>(
            name: "scheduler.appointments.cancelled",
            unit: "{appointment}",
            description: "Total number of confirmed service appointments cancelled.");

        _availabilityCheckDurationMs = meter.CreateHistogram<double>(
            name: "scheduler.availability.check.duration",
            unit: "ms",
            description: "Duration of real-time availability checks in milliseconds.");
    }

    public void RecordAppointmentCreated(string serviceTypeCode) =>
        _appointmentsCreated.Add(1, new KeyValuePair<string, object?>("service_type", serviceTypeCode));

    public void RecordBookingConflict(string reason) =>
        _appointmentsConflicts.Add(1, new KeyValuePair<string, object?>("reason", reason));

    public void RecordAppointmentCancelled() =>
        _appointmentsCancelled.Add(1);

    public void RecordAvailabilityCheckDuration(double elapsedMs) =>
        _availabilityCheckDurationMs.Record(elapsedMs);
}

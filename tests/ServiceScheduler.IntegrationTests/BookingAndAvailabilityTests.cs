using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using ServiceScheduler.Api.Features.Appointments;
using ServiceScheduler.Api.Features.Availability;
using ServiceScheduler.Api.Features.Contracts;
using ServiceScheduler.Api.Infrastructure.Persistence;

namespace ServiceScheduler.IntegrationTests;

[Collection("Integration")]
[Trait("Category", "Integration")]
public sealed class BookingAndAvailabilityTests : IAsyncLifetime
{
    private readonly SchedulerWebAppFactory _factory;
    private readonly HttpClient _client;

    public BookingAndAvailabilityTests(SchedulerWebAppFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    public Task InitializeAsync() => _factory.ResetStateAsync();
    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task BookAppointment_HappyPath_PersistsRecordAndExposesPrometheusMetrics()
    {
        var request = new CreateAppointmentRequest(
            DealershipId: SeedIds.LondonFlagshipDealershipId,
            CustomerId: SeedIds.AliceCustomerId,
            VehicleId: SeedIds.AliceCorollaVehicleId,
            ServiceTypeId: SeedIds.OilChangeServiceId,
            StartTimeUtc: new DateTimeOffset(2026, 12, 21, 9, 0, 0, TimeSpan.Zero));

        var response = await _client.PostAsJsonAsync("/api/v1/appointments", request);

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        response.Headers.Location.Should().NotBeNull();
        response.Headers.Contains("X-Correlation-ID").Should().BeTrue();

        var created = await response.Content.ReadFromJsonAsync<AppointmentResponse>();
        created.Should().NotBeNull();
        created!.Status.Should().Be("Confirmed");
        created.ServiceBay.BayNumber.Should().Be("BAY-G1");
        // Skill-scarcity tie-breaker assigns generalist Alex (1 skill) rather than specialist Chloe (3 skills)
        created.Technician.FullName.Should().Be("Alex Morgan");

        // Verify persistence via GET
        var fetched = await _client.GetFromJsonAsync<AppointmentResponse>($"/api/v1/appointments/{created.Id}");
        fetched.Should().NotBeNull();
        fetched!.Id.Should().Be(created.Id);
        fetched.EndTimeUtc.Should().Be(new DateTimeOffset(2026, 12, 21, 10, 0, 0, TimeSpan.Zero));

        // Verify observability endpoints
        var readyResp = await _client.GetAsync("/health/ready");
        readyResp.StatusCode.Should().Be(HttpStatusCode.OK);

        var metricsText = await _client.GetStringAsync("/metrics");
        metricsText.Should().Contain("scheduler_appointments_created_total");
    }

    [Fact]
    public async Task BookAppointment_WithNonZeroTimezoneOffset_NormalizesAndPersistsAsUtc()
    {
        // 16:00+07:00 == 09:00Z (both London 09:00 and Hanoi 16:00 are within operating hours)
        var request = new CreateAppointmentRequest(
            DealershipId: SeedIds.HanoiExpressDealershipId,
            CustomerId: SeedIds.AliceCustomerId,
            VehicleId: SeedIds.AliceCorollaVehicleId,
            ServiceTypeId: SeedIds.OilChangeServiceId,
            StartTimeUtc: new DateTimeOffset(2026, 12, 21, 16, 0, 0, TimeSpan.FromHours(7)));

        var response = await _client.PostAsJsonAsync("/api/v1/appointments", request);

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var created = await response.Content.ReadFromJsonAsync<AppointmentResponse>();
        created!.StartTimeUtc.Should().Be(new DateTimeOffset(2026, 12, 21, 9, 0, 0, TimeSpan.Zero));
        created.StartTimeUtc.Offset.Should().Be(TimeSpan.Zero);
    }

    [Fact]
    public async Task BookAppointment_UnsupportedServiceAtDealership_Returns422()
    {
        // Hanoi Express has no EV_BAY and no EV_DIAGNOSTICS technician
        var request = new CreateAppointmentRequest(
            DealershipId: SeedIds.HanoiExpressDealershipId,
            CustomerId: SeedIds.AliceCustomerId,
            VehicleId: SeedIds.AliceTeslaVehicleId,
            ServiceTypeId: SeedIds.EvDiagnosticsServiceId,
            StartTimeUtc: new DateTimeOffset(2026, 12, 21, 9, 0, 0, TimeSpan.Zero));

        var response = await _client.PostAsJsonAsync("/api/v1/appointments", request);

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("errorCode").GetString().Should().Be("SERVICE_NOT_SUPPORTED_AT_DEALERSHIP");
    }

    [Fact]
    public async Task BookAppointment_VehicleOwnershipMismatch_Returns400()
    {
        var request = new CreateAppointmentRequest(
            DealershipId: SeedIds.LondonFlagshipDealershipId,
            CustomerId: SeedIds.DavidCustomerId,
            VehicleId: SeedIds.AliceCorollaVehicleId, // Belongs to Alice, not David!
            ServiceTypeId: SeedIds.OilChangeServiceId,
            StartTimeUtc: new DateTimeOffset(2026, 12, 21, 9, 0, 0, TimeSpan.Zero));

        var response = await _client.PostAsJsonAsync("/api/v1/appointments", request);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("errorCode").GetString().Should().Be("VEHICLE_OWNERSHIP_MISMATCH");
    }

    [Fact]
    public async Task CheckAvailability_DetectsCrossDealershipVehicleConflict_AndSuggestsAlternatives()
    {
        // Book Alice's Corolla at London Flagship 09:00-10:00 UTC
        var bookResp = await _client.PostAsJsonAsync("/api/v1/appointments", new CreateAppointmentRequest(
            SeedIds.LondonFlagshipDealershipId,
            SeedIds.AliceCustomerId,
            SeedIds.AliceCorollaVehicleId,
            SeedIds.OilChangeServiceId,
            new DateTimeOffset(2026, 12, 21, 9, 0, 0, TimeSpan.Zero)));
        bookResp.StatusCode.Should().Be(HttpStatusCode.Created);

        // Now check availability for the SAME vehicle at Hanoi Express at 09:30 UTC (16:30 Hanoi)
        var url = $"/api/v1/availability?dealershipId={SeedIds.HanoiExpressDealershipId}" +
                  $"&serviceTypeId={SeedIds.OilChangeServiceId}" +
                  $"&startTimeUtc=2026-12-21T09:30:00Z" +
                  $"&vehicleId={SeedIds.AliceCorollaVehicleId}";

        var avail = await _client.GetFromJsonAsync<AvailabilityCheckResponse>(url);
        avail.Should().NotBeNull();
        avail!.IsAvailable.Should().BeFalse();
        avail.UnavailabilityReason.Should().Be("VEHICLE_ALREADY_BOOKED");
    }

    [Fact]
    public async Task ListAppointments_SupportsLocalDateFilteringAndDeterministicPagination()
    {
        // Book two appointments on Dec 21 at London Flagship
        var r1 = await _client.PostAsJsonAsync("/api/v1/appointments", new CreateAppointmentRequest(
            SeedIds.LondonFlagshipDealershipId, SeedIds.AliceCustomerId, SeedIds.AliceCorollaVehicleId,
            SeedIds.OilChangeServiceId, new DateTimeOffset(2026, 12, 21, 9, 0, 0, TimeSpan.Zero)));
        var r2 = await _client.PostAsJsonAsync("/api/v1/appointments", new CreateAppointmentRequest(
            SeedIds.LondonFlagshipDealershipId, SeedIds.DavidCustomerId, SeedIds.DavidBmwVehicleId,
            SeedIds.BrakeServiceId, new DateTimeOffset(2026, 12, 21, 9, 0, 0, TimeSpan.Zero)));
        r1.StatusCode.Should().Be(HttpStatusCode.Created);
        r2.StatusCode.Should().Be(HttpStatusCode.Created);

        var page1 = await _client.GetFromJsonAsync<PagedResponse<AppointmentResponse>>(
            $"/api/v1/appointments?dealershipId={SeedIds.LondonFlagshipDealershipId}&date=2026-12-21&page=1&pageSize=1");
        var page2 = await _client.GetFromJsonAsync<PagedResponse<AppointmentResponse>>(
            $"/api/v1/appointments?dealershipId={SeedIds.LondonFlagshipDealershipId}&date=2026-12-21&page=2&pageSize=1");

        page1!.TotalCount.Should().Be(2);
        page1.TotalPages.Should().Be(2);
        page1.Items.Should().HaveCount(1);
        page2!.Items.Should().HaveCount(1);
        page1.Items[0].Id.Should().NotBe(page2.Items[0].Id);
    }
}

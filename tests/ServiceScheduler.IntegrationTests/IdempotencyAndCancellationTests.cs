using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using ServiceScheduler.Api.Features.Appointments;
using ServiceScheduler.Api.Features.Contracts;
using ServiceScheduler.Api.Infrastructure.Persistence;

namespace ServiceScheduler.IntegrationTests;

[Collection("Integration")]
[Trait("Category", "Integration")]
public sealed class IdempotencyAndCancellationTests : IAsyncLifetime
{
    private readonly SchedulerWebAppFactory _factory;
    private readonly HttpClient _client;

    public IdempotencyAndCancellationTests(SchedulerWebAppFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    public Task InitializeAsync() => _factory.ResetStateAsync();
    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task IdempotencyKey_ReplaysSameAppointment_EvenWithDifferentUtcOffsetRepresentation()
    {
        var key = "idem-test-001";

        using var req1 = new HttpRequestMessage(HttpMethod.Post, "/api/v1/appointments")
        {
            Content = JsonContent.Create(new CreateAppointmentRequest(
                SeedIds.LondonFlagshipDealershipId,
                SeedIds.AliceCustomerId,
                SeedIds.AliceCorollaVehicleId,
                SeedIds.OilChangeServiceId,
                new DateTimeOffset(2026, 12, 21, 9, 0, 0, TimeSpan.Zero)))
        };
        req1.Headers.Add("Idempotency-Key", key);

        var resp1 = await _client.SendAsync(req1);
        resp1.StatusCode.Should().Be(HttpStatusCode.Created);
        var booking1 = await resp1.Content.ReadFromJsonAsync<AppointmentResponse>();

        // Replay with equivalent instant expressed as +07:00
        using var req2 = new HttpRequestMessage(HttpMethod.Post, "/api/v1/appointments")
        {
            Content = JsonContent.Create(new CreateAppointmentRequest(
                SeedIds.LondonFlagshipDealershipId,
                SeedIds.AliceCustomerId,
                SeedIds.AliceCorollaVehicleId,
                SeedIds.OilChangeServiceId,
                new DateTimeOffset(2026, 12, 21, 16, 0, 0, TimeSpan.FromHours(7))))
        };
        req2.Headers.Add("Idempotency-Key", key);

        var resp2 = await _client.SendAsync(req2);
        resp2.StatusCode.Should().Be(HttpStatusCode.OK);
        resp2.Headers.GetValues("Idempotency-Replayed").Should().Contain("true");
        var booking2 = await resp2.Content.ReadFromJsonAsync<AppointmentResponse>();
        booking2!.Id.Should().Be(booking1!.Id);
    }

    [Fact]
    public async Task IdempotencyKey_ReusedWithDifferentPayload_Returns409_AndDoesNotLeakAcrossCustomers()
    {
        var sharedKey = "shared-key-42";

        using var aliceReq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/appointments")
        {
            Content = JsonContent.Create(new CreateAppointmentRequest(
                SeedIds.LondonFlagshipDealershipId,
                SeedIds.AliceCustomerId,
                SeedIds.AliceCorollaVehicleId,
                SeedIds.OilChangeServiceId,
                new DateTimeOffset(2026, 12, 21, 9, 0, 0, TimeSpan.Zero)))
        };
        aliceReq.Headers.Add("Idempotency-Key", sharedKey);
        (await _client.SendAsync(aliceReq)).StatusCode.Should().Be(HttpStatusCode.Created);

        // Alice reuses the same key with a DIFFERENT start time -> 409 IDEMPOTENCY_KEY_CONFLICT
        using var aliceMismatchReq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/appointments")
        {
            Content = JsonContent.Create(new CreateAppointmentRequest(
                SeedIds.LondonFlagshipDealershipId,
                SeedIds.AliceCustomerId,
                SeedIds.AliceCorollaVehicleId,
                SeedIds.OilChangeServiceId,
                new DateTimeOffset(2026, 12, 21, 11, 0, 0, TimeSpan.Zero)))
        };
        aliceMismatchReq.Headers.Add("Idempotency-Key", sharedKey);
        var mismatchResp = await _client.SendAsync(aliceMismatchReq);
        mismatchResp.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var problem = await mismatchResp.Content.ReadFromJsonAsync<JsonElement>();
        problem.GetProperty("errorCode").GetString().Should().Be("IDEMPOTENCY_KEY_CONFLICT");

        // David independently uses the SAME key string -> succeeds with 201 (scoped per customer!)
        using var davidReq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/appointments")
        {
            Content = JsonContent.Create(new CreateAppointmentRequest(
                SeedIds.LondonFlagshipDealershipId,
                SeedIds.DavidCustomerId,
                SeedIds.DavidBmwVehicleId,
                SeedIds.BrakeServiceId,
                new DateTimeOffset(2026, 12, 21, 9, 0, 0, TimeSpan.Zero)))
        };
        davidReq.Headers.Add("Idempotency-Key", sharedKey);
        (await _client.SendAsync(davidReq)).StatusCode.Should().Be(HttpStatusCode.Created);
    }

    [Fact]
    public async Task CancelFutureAppointment_ReleasesResourcesAndIsIdempotent()
    {
        var slotStart = new DateTimeOffset(2026, 12, 21, 9, 0, 0, TimeSpan.Zero);

        var createResp = await _client.PostAsJsonAsync("/api/v1/appointments", new CreateAppointmentRequest(
            SeedIds.LondonFlagshipDealershipId,
            SeedIds.AliceCustomerId,
            SeedIds.AliceCorollaVehicleId,
            SeedIds.OilChangeServiceId,
            slotStart));
        var created = await createResp.Content.ReadFromJsonAsync<AppointmentResponse>();

        // Cancel first time -> 200 OK
        var cancel1 = await _client.PostAsync($"/api/v1/appointments/{created!.Id}/cancel", null);
        cancel1.StatusCode.Should().Be(HttpStatusCode.OK);
        var cancelled1 = await cancel1.Content.ReadFromJsonAsync<AppointmentResponse>();
        cancelled1!.Status.Should().Be("Cancelled");
        cancelled1.CancelledAtUtc.Should().NotBeNull();

        // Advance clock 5 minutes and cancel again -> idempotent 200 OK preserving original CancelledAtUtc
        _factory.TimeProvider.Advance(TimeSpan.FromMinutes(5));
        var cancel2 = await _client.PostAsync($"/api/v1/appointments/{created.Id}/cancel", null);
        cancel2.StatusCode.Should().Be(HttpStatusCode.OK);
        var cancelled2 = await cancel2.Content.ReadFromJsonAsync<AppointmentResponse>();
        cancelled2!.CancelledAtUtc.Should().Be(cancelled1.CancelledAtUtc);

        // Slot is now free -> David can book the exact same general bay & slot!
        var rebookResp = await _client.PostAsJsonAsync("/api/v1/appointments", new CreateAppointmentRequest(
            SeedIds.LondonFlagshipDealershipId,
            SeedIds.DavidCustomerId,
            SeedIds.DavidBmwVehicleId,
            SeedIds.OilChangeServiceId,
            slotStart));
        rebookResp.StatusCode.Should().Be(HttpStatusCode.Created);
    }

    [Fact]
    public async Task CancelStartedAppointment_IsRejectedWith409()
    {
        var slotStart = new DateTimeOffset(2026, 12, 21, 9, 0, 0, TimeSpan.Zero);

        var createResp = await _client.PostAsJsonAsync("/api/v1/appointments", new CreateAppointmentRequest(
            SeedIds.LondonFlagshipDealershipId,
            SeedIds.AliceCustomerId,
            SeedIds.AliceCorollaVehicleId,
            SeedIds.OilChangeServiceId,
            slotStart));
        var created = await createResp.Content.ReadFromJsonAsync<AppointmentResponse>();

        // Advance FakeTimeProvider to 09:00 UTC (appointment has now started)
        _factory.TimeProvider.SetUtcNow(slotStart);

        var cancelResp = await _client.PostAsync($"/api/v1/appointments/{created!.Id}/cancel", null);
        cancelResp.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var problem = await cancelResp.Content.ReadFromJsonAsync<JsonElement>();
        problem.GetProperty("errorCode").GetString().Should().Be("CANNOT_CANCEL_PAST_OR_STARTED_APPOINTMENT");
    }
}

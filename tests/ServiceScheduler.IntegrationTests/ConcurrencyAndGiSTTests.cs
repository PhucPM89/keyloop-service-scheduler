using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using ServiceScheduler.Api.Domain.Entities;
using ServiceScheduler.Api.Features.Appointments;
using ServiceScheduler.Api.Features.Contracts;
using ServiceScheduler.Api.Infrastructure.Http;
using ServiceScheduler.Api.Infrastructure.Persistence;

namespace ServiceScheduler.IntegrationTests;

[Collection("Integration")]
[Trait("Category", "Integration")]
public sealed class ConcurrencyAndGiSTTests : IAsyncLifetime
{
    private readonly SchedulerWebAppFactory _factory;
    private readonly HttpClient _client;

    public ConcurrencyAndGiSTTests(SchedulerWebAppFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    public Task InitializeAsync() => _factory.ResetStateAsync();
    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task TenConcurrentBookings_ForSingleGeneralBay_AllowsExactlyOneAndRejectsNine()
    {
        var slotStart = new DateTimeOffset(2026, 12, 21, 10, 0, 0, TimeSpan.Zero);

        // 10 simultaneous requests competing for London's single GENERAL bay (BAY-G1)
        var tasks = Enumerable.Range(0, 10).Select(i =>
        {
            var isAlice = i % 2 == 0;
            var req = new CreateAppointmentRequest(
                DealershipId: SeedIds.LondonFlagshipDealershipId,
                CustomerId: isAlice ? SeedIds.AliceCustomerId : SeedIds.DavidCustomerId,
                VehicleId: isAlice ? SeedIds.AliceCorollaVehicleId : SeedIds.DavidBmwVehicleId,
                ServiceTypeId: SeedIds.OilChangeServiceId,
                StartTimeUtc: slotStart);
            return _client.PostAsJsonAsync("/api/v1/appointments", req);
        }).ToArray();

        var responses = await Task.WhenAll(tasks);

        responses.Count(r => r.StatusCode == HttpStatusCode.Created).Should().Be(1);
        responses.Count(r => r.StatusCode == HttpStatusCode.Conflict).Should().Be(9);

        // Verify 409 responses include suggested alternative slots
        var conflictResp = responses.First(r => r.StatusCode == HttpStatusCode.Conflict);
        var problem = await conflictResp.Content.ReadFromJsonAsync<JsonElement>();
        problem.GetProperty("suggestedSlots").GetArrayLength().Should().BeGreaterThan(0);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        (await db.Appointments.CountAsync(a => a.Status == AppointmentStatus.Confirmed)).Should().Be(1);
    }

    [Fact]
    public async Task TenConcurrentBookings_ForTwoLiftBaysAndTwoBrakeTechs_AllowsExactlyTwoWithZeroFalseConflicts()
    {
        var slotStart = new DateTimeOffset(2026, 12, 21, 10, 0, 0, TimeSpan.Zero);

        // London Flagship has 2 LIFT bays (BAY-L1, BAY-L2) and 2 BRAKES technicians (Ben, Chloe)
        // Use 3 distinct vehicles across 10 requests so 2 distinct vehicles can legitimately win
        var requestSpecs = new[]
        {
            (SeedIds.AliceCustomerId, SeedIds.AliceCorollaVehicleId),
            (SeedIds.AliceCustomerId, SeedIds.AliceTeslaVehicleId),
            (SeedIds.DavidCustomerId, SeedIds.DavidBmwVehicleId)
        };

        var tasks = Enumerable.Range(0, 10).Select(i =>
        {
            var (custId, vehId) = requestSpecs[i % requestSpecs.Length];
            var req = new CreateAppointmentRequest(
                SeedIds.LondonFlagshipDealershipId,
                custId,
                vehId,
                SeedIds.BrakeServiceId,
                slotStart);
            return _client.PostAsJsonAsync("/api/v1/appointments", req);
        }).ToArray();

        var responses = await Task.WhenAll(tasks);

        var winners = responses.Where(r => r.StatusCode == HttpStatusCode.Created).ToList();
        winners.Should().HaveCount(2);
        responses.Count(r => r.StatusCode == HttpStatusCode.Conflict).Should().Be(8);

        var bookings = await Task.WhenAll(winners.Select(w => w.Content.ReadFromJsonAsync<AppointmentResponse>()));
        bookings.Select(b => b!.ServiceBay.Id).Distinct().Should().HaveCount(2);
        bookings.Select(b => b!.Technician.Id).Distinct().Should().HaveCount(2);
        bookings.Select(b => b!.Vehicle.Id).Distinct().Should().HaveCount(2);
    }

    [Fact]
    public async Task CrossDealershipConcurrentBooking_ForSameVehicle_PreventedByVehicleGiSTConstraint()
    {
        var slotStart = new DateTimeOffset(2026, 12, 21, 9, 0, 0, TimeSpan.Zero);

        // Different dealerships -> different advisory lock keys -> PostgreSQL Vehicle GiST constraint is the final arbiter!
        var londonTask = _client.PostAsJsonAsync("/api/v1/appointments", new CreateAppointmentRequest(
            SeedIds.LondonFlagshipDealershipId,
            SeedIds.AliceCustomerId,
            SeedIds.AliceCorollaVehicleId,
            SeedIds.OilChangeServiceId,
            slotStart));

        var hanoiTask = _client.PostAsJsonAsync("/api/v1/appointments", new CreateAppointmentRequest(
            SeedIds.HanoiExpressDealershipId,
            SeedIds.AliceCustomerId,
            SeedIds.AliceCorollaVehicleId,
            SeedIds.OilChangeServiceId,
            slotStart));

        var responses = await Task.WhenAll(londonTask, hanoiTask);

        responses.Count(r => r.StatusCode == HttpStatusCode.Created).Should().Be(1);
        responses.Count(r => r.StatusCode == HttpStatusCode.Conflict).Should().Be(1);

        var loser = responses.First(r => r.StatusCode == HttpStatusCode.Conflict);
        var problem = await loser.Content.ReadFromJsonAsync<JsonElement>();
        problem.GetProperty("errorCode").GetString().Should().Be("VEHICLE_ALREADY_BOOKED");
    }

    [Fact]
    public async Task DirectDatabaseBypass_IsStillBlockedByPostgreSqlGiSTExclusionConstraint()
    {
        // Proves Layer 2 (DB GiST exclusion constraint) fires with SQLSTATE 23P01
        // even if application-level advisory locks are bypassed completely.
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var now = SchedulerWebAppFactory.DefaultTestUtcNow;
        var first = new Appointment
        {
            Id = Guid.NewGuid(),
            DealershipId = SeedIds.LondonFlagshipDealershipId,
            CustomerId = SeedIds.AliceCustomerId,
            VehicleId = SeedIds.AliceCorollaVehicleId,
            ServiceTypeId = SeedIds.OilChangeServiceId,
            ServiceBayId = SeedIds.LondonGeneralBay1Id,
            TechnicianId = SeedIds.AlexGeneralTechId,
            StartTimeUtc = new DateTimeOffset(2026, 12, 21, 11, 0, 0, TimeSpan.Zero),
            EndTimeUtc = new DateTimeOffset(2026, 12, 21, 12, 0, 0, TimeSpan.Zero),
            Status = AppointmentStatus.Confirmed,
            CreatedAtUtc = now
        };

        db.Appointments.Add(first);
        await db.SaveChangesAsync();

        var overlappingSameBay = new Appointment
        {
            Id = Guid.NewGuid(),
            DealershipId = SeedIds.LondonFlagshipDealershipId,
            CustomerId = SeedIds.DavidCustomerId,
            VehicleId = SeedIds.DavidBmwVehicleId,
            ServiceTypeId = SeedIds.OilChangeServiceId,
            ServiceBayId = SeedIds.LondonGeneralBay1Id, // SAME BAY!
            TechnicianId = SeedIds.BenBrakeTechId,      // Different tech
            StartTimeUtc = new DateTimeOffset(2026, 12, 21, 11, 30, 0, TimeSpan.Zero),
            EndTimeUtc = new DateTimeOffset(2026, 12, 21, 12, 30, 0, TimeSpan.Zero),
            Status = AppointmentStatus.Confirmed,
            CreatedAtUtc = now
        };

        db.Appointments.Add(overlappingSameBay);

        var act = async () => await db.SaveChangesAsync();
        var ex = await act.Should().ThrowAsync<DbUpdateException>();
        var pgEx = ex.Which.InnerException.Should().BeOfType<PostgresException>().Subject;
        pgEx.SqlState.Should().Be(PostgresErrorMapper.ExclusionViolationSqlState);
        pgEx.ConstraintName.Should().Be(AppointmentConstraints.ServiceBayTimeExclusion);
    }
}

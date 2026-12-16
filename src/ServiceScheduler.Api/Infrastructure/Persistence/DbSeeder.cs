using Microsoft.EntityFrameworkCore;
using ServiceScheduler.Api.Domain.Entities;

namespace ServiceScheduler.Api.Infrastructure.Persistence;

/// <summary>
/// Deterministic well-known GUIDs for demo data so README cURL examples,
/// scripts/demo.http, and integration tests work identically out of the box.
/// </summary>
public static class SeedIds
{
    // Dealerships
    public static readonly Guid LondonFlagshipDealershipId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    public static readonly Guid HanoiExpressDealershipId = Guid.Parse("11111111-1111-1111-1111-111111111112");

    // Customers
    public static readonly Guid AliceCustomerId = Guid.Parse("22222222-2222-2222-2222-222222222221");
    public static readonly Guid DavidCustomerId = Guid.Parse("22222222-2222-2222-2222-222222222222");

    // Vehicles
    public static readonly Guid AliceCorollaVehicleId = Guid.Parse("33333333-3333-3333-3333-333333333331");
    public static readonly Guid AliceTeslaVehicleId = Guid.Parse("33333333-3333-3333-3333-333333333332");
    public static readonly Guid DavidBmwVehicleId = Guid.Parse("33333333-3333-3333-3333-333333333333");

    // Service Types
    public static readonly Guid OilChangeServiceId = Guid.Parse("44444444-4444-4444-4444-444444444441");
    public static readonly Guid BrakeServiceId = Guid.Parse("44444444-4444-4444-4444-444444444442");
    public static readonly Guid EvDiagnosticsServiceId = Guid.Parse("44444444-4444-4444-4444-444444444443");

    // Service Bays
    public static readonly Guid LondonGeneralBay1Id = Guid.Parse("55555555-5555-5555-5555-555555555551");
    public static readonly Guid LondonLiftBay1Id = Guid.Parse("55555555-5555-5555-5555-555555555552");
    public static readonly Guid LondonLiftBay2Id = Guid.Parse("55555555-5555-5555-5555-555555555553");
    public static readonly Guid LondonEvBay1Id = Guid.Parse("55555555-5555-5555-5555-555555555554");
    public static readonly Guid HanoiGeneralBay1Id = Guid.Parse("55555555-5555-5555-5555-555555555555");

    // Technicians
    public static readonly Guid AlexGeneralTechId = Guid.Parse("66666666-6666-6666-6666-666666666661");
    public static readonly Guid BenBrakeTechId = Guid.Parse("66666666-6666-6666-6666-666666666662");
    public static readonly Guid ChloeEvSpecialistTechId = Guid.Parse("66666666-6666-6666-6666-666666666663");
    public static readonly Guid MinhHanoiTechId = Guid.Parse("66666666-6666-6666-6666-666666666664");
}

public static class DbSeeder
{
    public static async Task InitializeDatabaseAsync(
        IServiceProvider services,
        IConfiguration configuration,
        ILogger logger,
        CancellationToken cancellationToken = default)
    {
        var autoMigrate = configuration.GetValue("Database:AutoMigrate", true);
        var seedDemoData = configuration.GetValue("Database:SeedDemoData", true);

        if (!autoMigrate && !seedDemoData)
        {
            return;
        }

        const int maxAttempts = 5;
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                using var scope = services.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

                if (autoMigrate)
                {
                    await db.Database.MigrateAsync(cancellationToken);
                }

                if (seedDemoData)
                {
                    await SeedAsync(db, cancellationToken);
                }

                return;
            }
            catch (Exception ex) when (attempt < maxAttempts && !cancellationToken.IsCancellationRequested)
            {
                var delay = TimeSpan.FromSeconds(Math.Pow(2, attempt - 1));
                logger.LogWarning(
                    ex,
                    "Database initialization attempt {Attempt}/{MaxAttempts} failed. Retrying in {DelaySeconds}s...",
                    attempt,
                    maxAttempts,
                    delay.TotalSeconds);
                await Task.Delay(delay, cancellationToken);
            }
        }
    }

    public static async Task SeedAsync(AppDbContext db, CancellationToken cancellationToken = default)
    {
        if (await db.Dealerships.AnyAsync(cancellationToken))
        {
            return;
        }

        var londonDealership = new Dealership
        {
            Id = SeedIds.LondonFlagshipDealershipId,
            Name = "Keyloop London Flagship",
            TimeZoneId = "Europe/London",
            OperatingHours = BuildOperatingHours(
                SeedIds.LondonFlagshipDealershipId,
                weekdayOpen: new TimeOnly(8, 0),
                weekdayClose: new TimeOnly(18, 0),
                saturdayOpen: new TimeOnly(9, 0),
                saturdayClose: new TimeOnly(13, 0))
        };

        var hanoiDealership = new Dealership
        {
            Id = SeedIds.HanoiExpressDealershipId,
            Name = "Keyloop Express Hanoi",
            TimeZoneId = "Asia/Ho_Chi_Minh",
            OperatingHours = BuildOperatingHours(
                SeedIds.HanoiExpressDealershipId,
                weekdayOpen: new TimeOnly(8, 0),
                weekdayClose: new TimeOnly(17, 30),
                saturdayOpen: new TimeOnly(8, 0),
                saturdayClose: new TimeOnly(17, 30))
        };

        var serviceTypes = new[]
        {
            new ServiceType
            {
                Id = SeedIds.OilChangeServiceId,
                Code = "OIL_CHANGE",
                Name = "Standard Oil & Filter Change",
                DurationMinutes = 60,
                RequiredSkill = "OIL_CHANGE",
                RequiredBayType = "GENERAL"
            },
            new ServiceType
            {
                Id = SeedIds.BrakeServiceId,
                Code = "BRAKE_SERVICE",
                Name = "Brake Pad & Rotor Inspection/Replacement",
                DurationMinutes = 90,
                RequiredSkill = "BRAKES",
                RequiredBayType = "LIFT"
            },
            new ServiceType
            {
                Id = SeedIds.EvDiagnosticsServiceId,
                Code = "EV_DIAGNOSTICS",
                Name = "High-Voltage EV Battery Diagnostics",
                DurationMinutes = 60,
                RequiredSkill = "EV_DIAGNOSTICS",
                RequiredBayType = "EV_BAY"
            }
        };

        var bays = new[]
        {
            new ServiceBay { Id = SeedIds.LondonGeneralBay1Id, DealershipId = londonDealership.Id, BayNumber = "BAY-G1", BayType = "GENERAL", IsActive = true },
            new ServiceBay { Id = SeedIds.LondonLiftBay1Id, DealershipId = londonDealership.Id, BayNumber = "BAY-L1", BayType = "LIFT", IsActive = true },
            new ServiceBay { Id = SeedIds.LondonLiftBay2Id, DealershipId = londonDealership.Id, BayNumber = "BAY-L2", BayType = "LIFT", IsActive = true },
            new ServiceBay { Id = SeedIds.LondonEvBay1Id, DealershipId = londonDealership.Id, BayNumber = "BAY-EV1", BayType = "EV_BAY", IsActive = true },
            new ServiceBay { Id = SeedIds.HanoiGeneralBay1Id, DealershipId = hanoiDealership.Id, BayNumber = "EXP-G1", BayType = "GENERAL", IsActive = true }
        };

        var technicians = new[]
        {
            new Technician
            {
                Id = SeedIds.AlexGeneralTechId,
                DealershipId = londonDealership.Id,
                FullName = "Alex Morgan",
                IsActive = true,
                Skills = new List<TechnicianSkill>
                {
                    new() { TechnicianId = SeedIds.AlexGeneralTechId, SkillCode = "OIL_CHANGE" }
                }
            },
            new Technician
            {
                Id = SeedIds.BenBrakeTechId,
                DealershipId = londonDealership.Id,
                FullName = "Ben Carter",
                IsActive = true,
                Skills = new List<TechnicianSkill>
                {
                    new() { TechnicianId = SeedIds.BenBrakeTechId, SkillCode = "OIL_CHANGE" },
                    new() { TechnicianId = SeedIds.BenBrakeTechId, SkillCode = "BRAKES" }
                }
            },
            new Technician
            {
                Id = SeedIds.ChloeEvSpecialistTechId,
                DealershipId = londonDealership.Id,
                FullName = "Chloe Evans",
                IsActive = true,
                Skills = new List<TechnicianSkill>
                {
                    new() { TechnicianId = SeedIds.ChloeEvSpecialistTechId, SkillCode = "OIL_CHANGE" },
                    new() { TechnicianId = SeedIds.ChloeEvSpecialistTechId, SkillCode = "BRAKES" },
                    new() { TechnicianId = SeedIds.ChloeEvSpecialistTechId, SkillCode = "EV_DIAGNOSTICS" }
                }
            },
            new Technician
            {
                Id = SeedIds.MinhHanoiTechId,
                DealershipId = hanoiDealership.Id,
                FullName = "Minh Nguyen",
                IsActive = true,
                Skills = new List<TechnicianSkill>
                {
                    new() { TechnicianId = SeedIds.MinhHanoiTechId, SkillCode = "OIL_CHANGE" }
                }
            }
        };

        var customers = new[]
        {
            new Customer
            {
                Id = SeedIds.AliceCustomerId,
                FullName = "Alice Johnson",
                Email = "alice.johnson@example.com",
                Phone = "+44-20-7946-0001"
            },
            new Customer
            {
                Id = SeedIds.DavidCustomerId,
                FullName = "David Smith",
                Email = "david.smith@example.com",
                Phone = "+44-20-7946-0002"
            }
        };

        var vehicles = new[]
        {
            new Vehicle
            {
                Id = SeedIds.AliceCorollaVehicleId,
                CustomerId = SeedIds.AliceCustomerId,
                Vin = "JTDBU4EE9A9012345",
                Make = "Toyota",
                Model = "Corolla",
                Year = 2022
            },
            new Vehicle
            {
                Id = SeedIds.AliceTeslaVehicleId,
                CustomerId = SeedIds.AliceCustomerId,
                Vin = "5YJ3E1EA7RF123456",
                Make = "Tesla",
                Model = "Model 3",
                Year = 2024
            },
            new Vehicle
            {
                Id = SeedIds.DavidBmwVehicleId,
                CustomerId = SeedIds.DavidCustomerId,
                Vin = "WBA5R1C55KFH67890",
                Make = "BMW",
                Model = "330i",
                Year = 2023
            }
        };

        db.Dealerships.AddRange(londonDealership, hanoiDealership);
        db.ServiceTypes.AddRange(serviceTypes);
        db.ServiceBays.AddRange(bays);
        db.Technicians.AddRange(technicians);
        db.Customers.AddRange(customers);
        db.Vehicles.AddRange(vehicles);

        await db.SaveChangesAsync(cancellationToken);
    }

    private static List<DealershipOperatingHour> BuildOperatingHours(
        Guid dealershipId,
        TimeOnly weekdayOpen,
        TimeOnly weekdayClose,
        TimeOnly saturdayOpen,
        TimeOnly saturdayClose)
    {
        return new List<DealershipOperatingHour>
        {
            new() { DealershipId = dealershipId, DayOfWeek = DayOfWeek.Monday, OpenTime = weekdayOpen, CloseTime = weekdayClose, IsClosed = false },
            new() { DealershipId = dealershipId, DayOfWeek = DayOfWeek.Tuesday, OpenTime = weekdayOpen, CloseTime = weekdayClose, IsClosed = false },
            new() { DealershipId = dealershipId, DayOfWeek = DayOfWeek.Wednesday, OpenTime = weekdayOpen, CloseTime = weekdayClose, IsClosed = false },
            new() { DealershipId = dealershipId, DayOfWeek = DayOfWeek.Thursday, OpenTime = weekdayOpen, CloseTime = weekdayClose, IsClosed = false },
            new() { DealershipId = dealershipId, DayOfWeek = DayOfWeek.Friday, OpenTime = weekdayOpen, CloseTime = weekdayClose, IsClosed = false },
            new() { DealershipId = dealershipId, DayOfWeek = DayOfWeek.Saturday, OpenTime = saturdayOpen, CloseTime = saturdayClose, IsClosed = false },
            new() { DealershipId = dealershipId, DayOfWeek = DayOfWeek.Sunday, OpenTime = null, CloseTime = null, IsClosed = true }
        };
    }
}

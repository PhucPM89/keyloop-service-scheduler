using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using ServiceScheduler.Api.Infrastructure.Persistence;
using Testcontainers.PostgreSql;

namespace ServiceScheduler.IntegrationTests;

public sealed class ResettableTimeProvider : TimeProvider
{
    private DateTimeOffset _utcNow;

    public ResettableTimeProvider(DateTimeOffset initialUtcNow) => _utcNow = initialUtcNow;

    public override DateTimeOffset GetUtcNow() => _utcNow;

    public void SetUtcNow(DateTimeOffset value) => _utcNow = value.ToUniversalTime();

    public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
}

[CollectionDefinition("Integration")]
public sealed class IntegrationTestCollection : ICollectionFixture<SchedulerWebAppFactory>
{
}

public sealed class SchedulerWebAppFactory : WebApplicationFactory<Program>, IAsyncLifetime
{
    // Monday, Dec 21, 2026 at 08:00:00 UTC (08:00 London GMT / 15:00 Hanoi ICT)
    public static readonly DateTimeOffset DefaultTestUtcNow =
        new(2026, 12, 21, 8, 0, 0, TimeSpan.Zero);

    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder()
        .WithImage("postgres:16-alpine")
        .WithDatabase("service_scheduler_test")
        .WithUsername("postgres")
        .WithPassword("postgres")
        .Build();

    public ResettableTimeProvider TimeProvider { get; } = new(DefaultTestUtcNow);

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting("ConnectionStrings:DefaultConnection", _postgres.GetConnectionString());
        builder.UseSetting("Database:AutoMigrate", "true");
        builder.UseSetting("Database:SeedDemoData", "true");
        builder.UseSetting("Swagger:Enabled", "true");

        builder.ConfigureServices(services =>
        {
            services.RemoveAll<TimeProvider>();
            services.AddSingleton<TimeProvider>(TimeProvider);
        });
    }

    public async Task InitializeAsync()
    {
        await _postgres.StartAsync();
        // Trigger startup migration & deterministic seeding once for the entire collection
        using var _ = CreateClient();
    }

    public async Task ResetStateAsync()
    {
        TimeProvider.SetUtcNow(DefaultTestUtcNow);
        using var scope = Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Database.ExecuteSqlRawAsync("TRUNCATE TABLE appointments;");
    }

    public new async Task DisposeAsync()
    {
        await base.DisposeAsync();
        await _postgres.DisposeAsync();
    }
}

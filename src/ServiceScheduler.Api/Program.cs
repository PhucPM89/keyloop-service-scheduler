using System.Reflection;
using System.Text.Json.Serialization;
using FluentValidation;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.EntityFrameworkCore;
using Microsoft.OpenApi.Models;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using Serilog;
using Serilog.Events;
using Serilog.Formatting.Compact;
using ServiceScheduler.Api.Features.Appointments;
using ServiceScheduler.Api.Features.Availability;
using ServiceScheduler.Api.Features.ReferenceData;
using ServiceScheduler.Api.Infrastructure.Http;
using ServiceScheduler.Api.Infrastructure.Observability;
using ServiceScheduler.Api.Infrastructure.Persistence;

var builder = WebApplication.CreateBuilder(args);

// Configure Serilog per-host (no static CreateBootstrapLogger) so WebApplicationFactory tests never freeze.
builder.Host.UseSerilog((context, services, loggerConfig) =>
{
    loggerConfig
        .ReadFrom.Configuration(context.Configuration)
        .MinimumLevel.Override("Microsoft.AspNetCore", LogEventLevel.Warning)
        .MinimumLevel.Override("Microsoft.EntityFrameworkCore.Database.Command", LogEventLevel.Warning)
        .Enrich.FromLogContext()
        .Enrich.WithProperty("Service", "ServiceScheduler.Api")
        .WriteTo.Console(new RenderedCompactJsonFormatter());
});

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<SchedulerMetrics>();

// Resolve connection string lazily from DI IConfiguration so WebApplicationFactory overrides apply cleanly.
// Explicit user-initiated transactions + Idempotency-Key handle retries cleanly;
// avoid EnableRetryOnFailure which conflicts with manual BeginTransactionAsync().
builder.Services.AddDbContext<AppDbContext>((sp, options) =>
{
    var cs = sp.GetRequiredService<IConfiguration>().GetConnectionString("DefaultConnection")
        ?? "Host=localhost;Port=5432;Database=service_scheduler;Username=postgres;Password=postgres";
    options.UseNpgsql(cs);
});

builder.Services.AddValidatorsFromAssemblyContaining<CreateAppointmentRequestValidator>();
builder.Services.AddExceptionHandler<GlobalExceptionHandler>();
builder.Services.AddProblemDetails();

builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
});

builder.Services.AddHealthChecks()
    .AddNpgSql(
        sp => sp.GetRequiredService<IConfiguration>().GetConnectionString("DefaultConnection")
            ?? "Host=localhost;Port=5432;Database=service_scheduler;Username=postgres;Password=postgres",
        name: "postgresql",
        tags: new[] { "ready" });

builder.Services.AddOpenTelemetry()
    .WithTracing(tracing => tracing
        .AddSource(SchedulerMetrics.ActivitySourceName)
        .AddAspNetCoreInstrumentation(options => options.RecordException = true))
    .WithMetrics(metrics => metrics
        .AddMeter(SchedulerMetrics.MeterName)
        .AddAspNetCoreInstrumentation()
        .AddPrometheusExporter());

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    options.SwaggerDoc("v1", new OpenApiInfo
    {
        Title = "Keyloop Unified Service Scheduler API",
        Version = "v1",
        Description = "Resource-constrained automotive service appointment scheduler with two-layer concurrency protection (deterministic PostgreSQL advisory locks + GiST exclusion constraints), scoped idempotency, and full observability."
    });

    var xmlFile = $"{Assembly.GetExecutingAssembly().GetName().Name}.xml";
    var xmlPath = Path.Combine(AppContext.BaseDirectory, xmlFile);
    if (File.Exists(xmlPath))
    {
        options.IncludeXmlComments(xmlPath);
    }
});

var app = builder.Build();

app.UseMiddleware<CorrelationIdMiddleware>();
app.UseExceptionHandler();
app.UseSerilogRequestLogging(options =>
{
    options.MessageTemplate = "HTTP {RequestMethod} {RequestPath} responded {StatusCode} in {Elapsed:0.0000} ms";
});

if (app.Configuration.GetValue("Swagger:Enabled", true))
{
    app.UseSwagger();
    app.UseSwaggerUI(options =>
    {
        options.SwaggerEndpoint("/swagger/v1/swagger.json", "Unified Service Scheduler API v1");
        options.DocumentTitle = "Keyloop Unified Service Scheduler";
    });
}

// Health endpoints (Liveness vs Readiness) + Prometheus metrics
app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false })
    .WithTags("Observability");
app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = r => r.Tags.Contains("ready") })
    .WithTags("Observability");
app.MapHealthChecks("/health", new HealthCheckOptions { Predicate = r => r.Tags.Contains("ready") })
    .WithTags("Observability");
app.MapPrometheusScrapingEndpoint("/metrics");

// Vertical Slice Business Endpoints
app.MapGetReferenceData();
app.MapCheckAvailability();
app.MapBookAppointment();
app.MapGetAppointmentById();
app.MapListAppointments();
app.MapCancelAppointment();

// Apply EF Core migrations (including btree_gist & GiST constraints) and seed deterministic demo data
var startupLogger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Startup");
await DbSeeder.InitializeDatabaseAsync(app.Services, app.Configuration, startupLogger);

app.Run();

public partial class Program;

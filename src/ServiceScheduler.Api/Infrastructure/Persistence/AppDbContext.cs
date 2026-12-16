using Microsoft.EntityFrameworkCore;
using ServiceScheduler.Api.Domain.Entities;

namespace ServiceScheduler.Api.Infrastructure.Persistence;

public static class AppointmentConstraints
{
    public const string ConfirmedStatusLiteral = nameof(AppointmentStatus.Confirmed);

    public const string ServiceBayTimeExclusion = "excl_appointments_service_bay_time";
    public const string TechnicianTimeExclusion = "excl_appointments_technician_time";
    public const string VehicleTimeExclusion = "excl_appointments_vehicle_time";
    public const string CustomerIdempotencyKeyUniqueIndex = "ux_appointments_customer_idempotency_key";
}

public sealed class AppDbContext : DbContext
{
    public AppDbContext(DbContextOptions<AppDbContext> options)
        : base(options)
    {
    }

    public DbSet<Dealership> Dealerships => Set<Dealership>();
    public DbSet<DealershipOperatingHour> DealershipOperatingHours => Set<DealershipOperatingHour>();
    public DbSet<Customer> Customers => Set<Customer>();
    public DbSet<Vehicle> Vehicles => Set<Vehicle>();
    public DbSet<ServiceType> ServiceTypes => Set<ServiceType>();
    public DbSet<ServiceBay> ServiceBays => Set<ServiceBay>();
    public DbSet<Technician> Technicians => Set<Technician>();
    public DbSet<TechnicianSkill> TechnicianSkills => Set<TechnicianSkill>();
    public DbSet<Appointment> Appointments => Set<Appointment>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<Dealership>(entity =>
        {
            entity.ToTable("dealerships");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.Name).HasColumnName("name").HasMaxLength(200).IsRequired();
            entity.Property(x => x.TimeZoneId).HasColumnName("time_zone_id").HasMaxLength(100).IsRequired();
        });

        modelBuilder.Entity<DealershipOperatingHour>(entity =>
        {
            entity.ToTable("dealership_operating_hours", t =>
            {
                t.HasCheckConstraint(
                    "ck_dealership_operating_hours_valid",
                    "(is_closed = true AND open_time IS NULL AND close_time IS NULL) OR " +
                    "(is_closed = false AND open_time IS NOT NULL AND close_time IS NOT NULL AND close_time > open_time)");
            });

            entity.HasKey(x => new { x.DealershipId, x.DayOfWeek });
            entity.Property(x => x.DealershipId).HasColumnName("dealership_id");
            entity.Property(x => x.DayOfWeek).HasColumnName("day_of_week");
            entity.Property(x => x.OpenTime).HasColumnName("open_time");
            entity.Property(x => x.CloseTime).HasColumnName("close_time");
            entity.Property(x => x.IsClosed).HasColumnName("is_closed");

            entity.HasOne(x => x.Dealership)
                .WithMany(d => d.OperatingHours)
                .HasForeignKey(x => x.DealershipId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<Customer>(entity =>
        {
            entity.ToTable("customers");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.FullName).HasColumnName("full_name").HasMaxLength(200).IsRequired();
            entity.Property(x => x.Email).HasColumnName("email").HasMaxLength(256).IsRequired();
            entity.Property(x => x.Phone).HasColumnName("phone").HasMaxLength(50).IsRequired();
            entity.HasIndex(x => x.Email).IsUnique().HasDatabaseName("ux_customers_email");
        });

        modelBuilder.Entity<Vehicle>(entity =>
        {
            entity.ToTable("vehicles");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.CustomerId).HasColumnName("customer_id");
            entity.Property(x => x.Vin).HasColumnName("vin").HasMaxLength(32).IsRequired();
            entity.Property(x => x.Make).HasColumnName("make").HasMaxLength(100).IsRequired();
            entity.Property(x => x.Model).HasColumnName("model").HasMaxLength(100).IsRequired();
            entity.Property(x => x.Year).HasColumnName("year");

            entity.HasIndex(x => x.Vin).IsUnique().HasDatabaseName("ux_vehicles_vin");
            entity.HasIndex(x => x.CustomerId).HasDatabaseName("ix_vehicles_customer_id");

            entity.HasOne(x => x.Customer)
                .WithMany(c => c.Vehicles)
                .HasForeignKey(x => x.CustomerId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<ServiceType>(entity =>
        {
            entity.ToTable("service_types", t =>
            {
                t.HasCheckConstraint("ck_service_types_duration_positive", "duration_minutes > 0");
            });

            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.Code).HasColumnName("code").HasMaxLength(64).IsRequired();
            entity.Property(x => x.Name).HasColumnName("name").HasMaxLength(200).IsRequired();
            entity.Property(x => x.DurationMinutes).HasColumnName("duration_minutes");
            entity.Property(x => x.RequiredSkill).HasColumnName("required_skill").HasMaxLength(64).IsRequired();
            entity.Property(x => x.RequiredBayType).HasColumnName("required_bay_type").HasMaxLength(64).IsRequired();

            entity.HasIndex(x => x.Code).IsUnique().HasDatabaseName("ux_service_types_code");
        });

        modelBuilder.Entity<ServiceBay>(entity =>
        {
            entity.ToTable("service_bays");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.DealershipId).HasColumnName("dealership_id");
            entity.Property(x => x.BayNumber).HasColumnName("bay_number").HasMaxLength(32).IsRequired();
            entity.Property(x => x.BayType).HasColumnName("bay_type").HasMaxLength(64).IsRequired();
            entity.Property(x => x.IsActive).HasColumnName("is_active");

            entity.HasIndex(x => new { x.DealershipId, x.BayNumber })
                .IsUnique()
                .HasDatabaseName("ux_service_bays_dealership_number");

            entity.HasOne(x => x.Dealership)
                .WithMany(d => d.ServiceBays)
                .HasForeignKey(x => x.DealershipId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<Technician>(entity =>
        {
            entity.ToTable("technicians");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.DealershipId).HasColumnName("dealership_id");
            entity.Property(x => x.FullName).HasColumnName("full_name").HasMaxLength(200).IsRequired();
            entity.Property(x => x.IsActive).HasColumnName("is_active");

            entity.HasIndex(x => x.DealershipId).HasDatabaseName("ix_technicians_dealership_id");

            entity.HasOne(x => x.Dealership)
                .WithMany(d => d.Technicians)
                .HasForeignKey(x => x.DealershipId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<TechnicianSkill>(entity =>
        {
            entity.ToTable("technician_skills");
            entity.HasKey(x => new { x.TechnicianId, x.SkillCode });
            entity.Property(x => x.TechnicianId).HasColumnName("technician_id");
            entity.Property(x => x.SkillCode).HasColumnName("skill_code").HasMaxLength(64).IsRequired();

            entity.HasOne(x => x.Technician)
                .WithMany(t => t.Skills)
                .HasForeignKey(x => x.TechnicianId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<Appointment>(entity =>
        {
            entity.ToTable("appointments", t =>
            {
                t.HasCheckConstraint(
                    "ck_appointments_time_range_valid",
                    "end_time_utc > start_time_utc");
            });

            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.DealershipId).HasColumnName("dealership_id");
            entity.Property(x => x.CustomerId).HasColumnName("customer_id");
            entity.Property(x => x.VehicleId).HasColumnName("vehicle_id");
            entity.Property(x => x.ServiceTypeId).HasColumnName("service_type_id");
            entity.Property(x => x.ServiceBayId).HasColumnName("service_bay_id");
            entity.Property(x => x.TechnicianId).HasColumnName("technician_id");
            entity.Property(x => x.StartTimeUtc).HasColumnName("start_time_utc");
            entity.Property(x => x.EndTimeUtc).HasColumnName("end_time_utc");
            entity.Property(x => x.Status)
                .HasColumnName("status")
                .HasConversion<string>()
                .HasMaxLength(32)
                .IsRequired();
            entity.Property(x => x.IdempotencyKey).HasColumnName("idempotency_key").HasMaxLength(128);
            entity.Property(x => x.IdempotencyRequestHash).HasColumnName("idempotency_request_hash").HasMaxLength(64);
            entity.Property(x => x.CreatedAtUtc).HasColumnName("created_at_utc");
            entity.Property(x => x.CancelledAtUtc).HasColumnName("cancelled_at_utc");

            // Partial B-Tree indexes for zero sequential scans on active availability/overlap checks
            entity.HasIndex(x => new { x.DealershipId, x.StartTimeUtc, x.EndTimeUtc })
                .HasDatabaseName("ix_appointments_dealership_confirmed_time")
                .HasFilter($"status = '{AppointmentConstraints.ConfirmedStatusLiteral}'");

            entity.HasIndex(x => new { x.VehicleId, x.StartTimeUtc, x.EndTimeUtc })
                .HasDatabaseName("ix_appointments_vehicle_confirmed_time")
                .HasFilter($"status = '{AppointmentConstraints.ConfirmedStatusLiteral}'");

            // Stable deterministic pagination index
            entity.HasIndex(x => new { x.DealershipId, x.StartTimeUtc, x.Id })
                .HasDatabaseName("ix_appointments_dealership_start_id");

            // Customer-scoped idempotency uniqueness
            entity.HasIndex(x => new { x.CustomerId, x.IdempotencyKey })
                .IsUnique()
                .HasDatabaseName(AppointmentConstraints.CustomerIdempotencyKeyUniqueIndex)
                .HasFilter("idempotency_key IS NOT NULL");

            entity.HasOne(x => x.Dealership).WithMany(d => d.Appointments).HasForeignKey(x => x.DealershipId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(x => x.Customer).WithMany(c => c.Appointments).HasForeignKey(x => x.CustomerId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(x => x.Vehicle).WithMany(v => v.Appointments).HasForeignKey(x => x.VehicleId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(x => x.ServiceType).WithMany().HasForeignKey(x => x.ServiceTypeId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(x => x.ServiceBay).WithMany(b => b.Appointments).HasForeignKey(x => x.ServiceBayId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(x => x.Technician).WithMany(t => t.Appointments).HasForeignKey(x => x.TechnicianId).OnDelete(DeleteBehavior.Restrict);
        });
    }
}

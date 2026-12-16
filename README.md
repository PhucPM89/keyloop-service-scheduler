# Keyloop Technical Assessment — The Unified Service Scheduler (Scenario A)

A production-grade **.NET 8 + PostgreSQL 16** backend service implementing **Scenario A: The Unified Service Scheduler**.

It replaces manual dealership booking sheets with a concurrency-safe REST API that verifies real-time **Service Bay**, **qualified Technician**, and **Vehicle** availability before persisting confirmed appointments.

> **Architecture & System Design:** See [docs/SYSTEM_DESIGN.md](docs/SYSTEM_DESIGN.md) for the full architecture diagram, ERD, sequence diagram, Architecture Decision Records (ADR), observability strategy, and explicit assumptions.

---

## Key Highlights

- **Vertical Slice Architecture + Pure Domain Core:** Minimal API features in `Features/` stay concise and readable, while pure scheduling rules (`TimeSlot`, `BusinessHoursPolicy`, `ResourceMatcher`, `SuggestedSlotFinder`) have zero EF Core or HTTP dependencies.
- **Two-Layer Double-Booking Protection:**
  1. **Deterministic PostgreSQL Advisory Lock** (`pg_advisory_xact_lock` using SHA-256 `Int64` over dealership + local date, `SET LOCAL lock_timeout = '5s'`).
  2. **Three PostgreSQL GiST Exclusion Constraints (`btree_gist`)** on `service_bay_id`, `technician_id`, and `vehicle_id` (`WHERE status = 'Confirmed'`), guaranteeing zero double-booking even across dealerships or multiple API replicas.
- **Smart Resource Assignment:** Balances daily workload across bays/technicians and uses a **skill-scarcity tie-breaker (`Skills.Count ASC`)** to keep rare specialists (e.g., `EV_DIAGNOSTICS`) available for specialized jobs.
- **Real-World Domain Polish:** Timezone/DST-safe operating hours (`DealershipOperatingHours`), whole-minute UTC normalization, customer-scoped `Idempotency-Key` with canonical payload hashing, `422` vs `409` error distinction with up to 3 snapped `suggestedSlots`, and idempotent cancellation.
- **Observability & GDPR Hygiene:** PII-free Serilog JSON logs (opaque IDs only — never customer name/email/phone or VIN), sanitized `X-Correlation-ID`, OpenTelemetry + Prometheus `/metrics`, and split `/health/live` & `/health/ready` probes.

---

## Quick Start (Recommended: 1 Command with Docker)

### Prerequisites
- [Docker Desktop](https://www.docker.com/products/docker-desktop/) (for running API + PostgreSQL 16 and Integration Tests)
- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) (for local build & unit tests)

### Run the Service + PostgreSQL 16
```bash
docker compose up --build
```
On startup, the API automatically applies EF Core migrations (including `btree_gist` and the 3 GiST exclusion constraints) and seeds deterministic demo data.

Once running, open:
- **Interactive Swagger UI (OpenAPI 3.0):** http://localhost:8080/swagger
- **Health (Readiness / DB check):** http://localhost:8080/health/ready
- **Health (Liveness):** http://localhost:8080/health/live
- **Prometheus Metrics:** http://localhost:8080/metrics

---

## Testing the API (Client Stub / cURL Examples)

All demo IDs are deterministic (see `DbSeeder.cs`). You can run requests interactively via **Swagger UI**, open [scripts/demo.http](scripts/demo.http) in VS Code / Rider, or copy-paste these `cURL` commands:

### 1. Inspect seeded reference data
```bash
curl -s http://localhost:8080/api/v1/reference-data | jq
```

### 2. Check real-time availability (London Flagship, Oil Change, Monday 09:00 UTC)
```bash
curl -s "http://localhost:8080/api/v1/availability?dealershipId=11111111-1111-1111-1111-111111111111&serviceTypeId=44444444-4444-4444-4444-444444444441&startTimeUtc=2026-12-21T09:00:00Z&vehicleId=33333333-3333-3333-3333-333333333331"
```

### 3. Book a confirmed appointment (with `Idempotency-Key`)
```bash
curl -i -X POST http://localhost:8080/api/v1/appointments \
  -H "Content-Type: application/json" \
  -H "Idempotency-Key: booking-demo-001" \
  -d '{
    "dealershipId": "11111111-1111-1111-1111-111111111111",
    "customerId": "22222222-2222-2222-2222-222222222221",
    "vehicleId": "33333333-3333-3333-3333-333333333331",
    "serviceTypeId": "44444444-4444-4444-4444-444444444441",
    "startTimeUtc": "2026-12-21T09:00:00Z"
  }'
```
*(Re-running the exact same command returns `200 OK` with `Idempotency-Replayed: true`. Booking a different vehicle at `09:30` for the same single `GENERAL` bay returns `409 Conflict` with up to 3 `suggestedSlots`.)*

### 4. Cancel an appointment (frees Bay, Technician, and Vehicle immediately)
```bash
curl -i -X POST http://localhost:8080/api/v1/appointments/<APPOINTMENT_ID>/cancel
```

---

## Building & Running Tests Locally

### Build the solution
```bash
dotnet build ServiceScheduler.sln
```

### Run Fast Pure Unit Tests (No Docker required, runs in <1 second)
```bash
dotnet test --filter Category=Unit
```
Covers:
- `TimeSlot` overlap & back-to-back boundary math, UTC offset normalization, whole-minute validation.
- `BusinessHoursPolicy` including Saturday half-day overflow, Sunday closed, 90-day horizon, `Europe/London` DST (BST vs GMT), and fail-fast invalid timezone handling.
- `ResourceMatcher` including daily load balancing, skill-scarcity tie-breaker (`Skills.Count ASC`), cancelled slot release, cross-dealership vehicle conflict detection, and dealership capability detection.
- `SuggestedSlotFinder` 30-minute UTC snapping, closing-time bounds, and vehicle conflict awareness.
- `BookingKeyHelper` deterministic SHA-256 lock keys, canonical UTC payload hashing, and header injection sanitization.

### Run Full Suite Including Real PostgreSQL 16 Integration & 10x Concurrency Tests (Requires Docker running)
```bash
dotnet test
```
Uses **Testcontainers for .NET (`postgres:16-alpine`)** to run real EF Core migrations and verify:
- **10x Concurrent Bookings (1 Bay):** `Task.WhenAll` → exactly **1** `201 Created`, **9** `409 Conflict` (with `suggestedSlots`), 1 DB row.
- **10x Concurrent Bookings (2 Lift Bays + 2 Brake Techs):** exactly **2** `201 Created` (zero false conflicts), **8** `409 Conflict`.
- **Cross-Dealership Vehicle Concurrency:** same vehicle booked simultaneously at London & Hanoi → blocked by PostgreSQL `excl_appointments_vehicle_time` (`409 VEHICLE_ALREADY_BOOKED`).
- **Direct DB GiST Bypass Proof:** inserting overlapping rows directly via `AppDbContext` still triggers PostgreSQL `SQLSTATE 23P01`.
- **Scoped Idempotency, Non-Zero `+07:00` Offset, `422` Unsupported Service, Past Cancellation via `FakeTimeProvider`, and Prometheus `/metrics`.**

---

## Project Structure

```text
keyloop-service-scheduler/
├── docs/
│   └── SYSTEM_DESIGN.md                     # Architecture, ERD, Sequence, ADRs, Observability, GenAI Design Notes
├── src/ServiceScheduler.Api/
│   ├── Domain/                              # Pure domain core (zero EF/HTTP dependencies)
│   │   ├── Entities/                        # Dealership (+OperatingHours), Customer, Vehicle, ServiceType, Bay, Tech, Appointment
│   │   ├── ValueObjects/TimeSlot.cs         # Half-open [StartUtc, EndUtc) interval math
│   │   ├── Policies/                        # BusinessHoursPolicy, ResourceMatcher, SuggestedSlotFinder, BookingKeyHelper
│   │   └── Exceptions/DomainException.cs    # Typed HTTP-mapped domain exceptions
│   ├── Features/                            # Vertical Slice Minimal API endpoints
│   │   ├── Contracts/ApiContracts.cs
│   │   ├── Availability/CheckAvailability.cs
│   │   ├── Appointments/                    # BookAppointment, GetAppointmentById, ListAppointments, CancelAppointment
│   │   └── ReferenceData/GetReferenceData.cs
│   ├── Infrastructure/
│   │   ├── Persistence/                     # AppDbContext, Migrations (+btree_gist/GiST), DbSeeder, SchedulingQueries
│   │   ├── Observability/                   # SchedulerMetrics, CorrelationIdMiddleware
│   │   └── Http/                            # GlobalExceptionHandler (ProblemDetails + PG mapping), ValidationFilter
│   └── Program.cs
├── tests/
│   ├── ServiceScheduler.UnitTests/          # Pure domain tests (no Docker required)
│   └── ServiceScheduler.IntegrationTests/   # Real PostgreSQL 16 + Testcontainers + 10x concurrency tests
├── scripts/demo.http                        # Runnable HTTP client stub
├── Dockerfile                               # Multi-stage .NET 8 non-root image
├── docker-compose.yml                       # 1-command PostgreSQL 16 + API stack
└── README.md
```

---

## AI Collaboration Narrative

### 1. High-Level Strategy for Directing AI
Instead of asking an AI tool to "generate a booking API in one prompt," I used **Google Antigravity** through a disciplined **Spec → Red-Team Critique → Implement → Verify** workflow:
1. **Design Before Code:** Started with an initial blueprint (v1) and ran structured adversarial critique rounds comparing 6 concurrency/architecture models (SQLite vs. PostgreSQL GiST, 15-min Slot-Bucket Ledger, DDD Aggregate + OCC, Redis Distributed Lock, PostgreSQL `SERIALIZABLE`, and `FOR UPDATE / SKIP LOCKED`) before finalizing Vertical Slice + Pure Domain + Advisory Lock + 3 GiST Exclusion Constraints.
2. **Scoped Implementation:** Directed the AI layer by layer — pure domain core first, then EF Core persistence and migrations, then vertical slice endpoints, then unit and Testcontainers integration tests — verifying compilation and behavior at each milestone.

### 2. Concrete Bugs & Edge Cases Caught During Verification & Review
Critically auditing AI-generated designs and draft code surfaced several real-world defects that were explicitly fixed and covered by tests:

- **Silent Timezone Fallback Bug:** An early draft of `BusinessHoursPolicy` caught `TimeZoneNotFoundException` and silently fell back to `TimeZoneInfo.Utc`. I rejected this anti-pattern so misconfigured dealerships fail fast instead of silently shifting booking hours by hours.
- **Process-Randomized Advisory Lock Keys:** `.NET`'s `string.GetHashCode()` is randomized per process restart — which would silently break `pg_advisory_xact_lock` across multiple API replicas. Replaced it with a deterministic namespaced **SHA-256 `Int64`** hash (`BookingKeyHelper.ComputeDealershipDayLockKey`).
- **Cross-Dealership Vehicle Double-Booking & `GET /availability` Blind Spot:** Initial design only constrained bays/technicians and queried appointments filtered by `dealership_id`. Added a **3rd PostgreSQL GiST exclusion constraint on `vehicle_id`** and expanded availability queries to `(dealership_id = @d OR vehicle_id = @v)` so cross-dealership vehicle conflicts are caught both on read and under concurrent writes.
- **PostgreSQL Aborted Transaction (`25P02`) on Idempotency Races:** Catching `23505` inside an open PostgreSQL transaction and immediately querying the existing row fails with `SQLSTATE 25P02 (in_failed_sql_transaction)`. Fixed by explicitly calling `RollbackAsync()` and `ChangeTracker.Clear()` before recovering the committed idempotent record.
- **EF Core Exception Wrapping Difference (`55P03`):** `SaveChangesAsync()` wraps PostgreSQL errors inside `DbUpdateException`, whereas `ExecuteSqlInterpolatedAsync()` throws `PostgresException` directly on `lock_timeout` (`55P03`). Updated `PostgresErrorMapper` and `GlobalExceptionHandler` to handle both paths cleanly and return `503 Service Unavailable` with `Retry-After`.
- **Npgsql Non-Zero `DateTimeOffset` & Microsecond Drift:** Passing non-zero offsets (e.g., `+07:00`) directly to Npgsql `timestamptz` throws at runtime, and 7-digit .NET ticks truncate against 6-digit PostgreSQL microseconds. Enforced whole-minute UTC normalization via `TimeSlot` and covered `+07:00` payloads in integration tests.
- **GDPR/PII Log Hygiene & Serilog Test Freezing:** Stripped customer PII (`FullName`, `Email`, `Phone`, `VIN`) from all structured logs (logging opaque IDs only) and avoided static `Serilog.Log.CreateBootstrapLogger()` so `WebApplicationFactory` integration tests never fail with *"The logger is already frozen"*.
- **Live Test Verification Fixes (`WebApplicationFactory` & `FakeTimeProvider`):** Running the real Testcontainers PostgreSQL suite caught two integration traps: (1) eagerly reading `builder.Configuration.GetConnectionString(...)` in `Program.cs` before `WebApplicationFactory` configuration overrides applied (fixed by resolving `IConfiguration` lazily inside DI callbacks and using `UseSetting`), and (2) `FakeTimeProvider.SetUtcNow()` forbidding backward clock resets between tests (solved with a clean `ResettableTimeProvider` test double).

### 3. How Final Quality Was Ensured
- **100% Ownership:** Every architectural trade-off, SQL constraint, error code, and assumption was reviewed and traced directly to domain requirements.
- **Automated Proof:** Verified pure business logic via fast xUnit unit tests (including `Europe/London` DST and skill-scarcity matching) and verified concurrency/database integrity against real **PostgreSQL 16** containers via Testcontainers (10x concurrent booking races, cross-dealership vehicle races, and direct DB GiST bypass tests).

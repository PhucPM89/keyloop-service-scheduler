# System Design Document — The Unified Service Scheduler (Scenario A)

## 1. Overview & Problem Statement

Automotive dealerships often manage service bookings across spreadsheets or disconnected calendars, causing double-booked bays, mismatched technician skills, and poor visibility into real-time capacity.

**The Unified Service Scheduler** is a .NET 8 + PostgreSQL 16 backend service that replaces manual booking with a reliable, concurrency-safe RESTful API:
1. Accepts resource-constrained appointment requests for a **Customer**, **Vehicle**, **Service Type**, and **Dealership** at a desired time.
2. Verifies **real-time availability** of both a compatible **Service Bay** and a **qualified Technician** (plus global **Vehicle** non-overlap) for the full service duration.
3. Persists a **confirmed Appointment record** linking customer, vehicle, technician, and service bay, with two-layer protection against concurrent double-booking.

---

## 2. Explicit Assumptions (Addressing Ambiguity)

| Area | Assumption | Rationale |
| :--- | :--- | :--- |
| **Time Representation** | All timestamps are normalized and stored in **UTC** (ISO-8601). Clients may send any valid offset (e.g., `+07:00` or `Z`); the API normalizes to UTC immediately. Operating hours are evaluated in the **dealership's local timezone** (`TimeZoneInfo`). | Eliminates DST and timezone bugs across multi-region dealerships while remaining Npgsql-safe. |
| **Timestamp Granularity** | Requested `startTimeUtc` must be aligned to whole minutes (`Second == 0`, zero sub-second fraction). | Matches real scheduling behavior and avoids .NET 100ns tick vs. PostgreSQL microsecond truncation drift. |
| **Booking Horizon** | Appointments must be in the future and at most **90 days** ahead. | Prevents historical back-dating and unbounded far-future bookings. |
| **Operating Hours** | Each dealership defines per-day `DealershipOperatingHours` (`DayOfWeek`, nullable `OpenTime`/`CloseTime`, `IsClosed`). An appointment must start and end on the same local calendar day within `[OpenTime, CloseTime]` (ending exactly at `CloseTime` is allowed). | Supports weekday/Saturday half-day/Sunday closed schedules without hardcoded day rules. |
| **Half-Open Intervals** | Appointments occupy `[StartTimeUtc, EndTimeUtc)`. Back-to-back bookings (`09:00–10:00` and `10:00–11:00`) do **not** overlap. | Standard scheduling interval semantics matching PostgreSQL `tstzrange(..., '[)')`. |
| **Dealership Capability vs. Capacity** | If a dealership has zero active bays matching `RequiredBayType` or zero active technicians with `RequiredSkill`, the API returns `422 Unprocessable Entity` (`SERVICE_NOT_SUPPORTED_AT_DEALERSHIP`) rather than `409 Conflict`. | Clearly separates permanent lack of capability from temporary busy slots. |
| **Technician Shifts** | Active technicians are available during dealership operating hours unless assigned to an overlapping `Confirmed` appointment. | Clean v1 scope; extensible via a future `TechnicianShift` table. |
| **Assignment Policy** | Among available bays, choose the least loaded that day. Among available qualified technicians, balance daily load first, then prefer **fewer total skills (`Skills.Count ASC`)** so rare specialists (e.g., `EV_DIAGNOSTICS`) remain free for specialized work. | Balances workload fairly while preserving scarce specialist capacity. |
| **Vehicle Ownership & Global Exclusivity** | The requested `Vehicle` must belong to the requested `Customer`, and a vehicle cannot be booked at two dealerships simultaneously. | Prevents unauthorized bookings and physically impossible double-bookings. |
| **Scoped Idempotency** | `POST /api/v1/appointments` accepts an optional `Idempotency-Key` header (scoped per `(CustomerId, IdempotencyKey)` with canonical SHA-256 payload hash). Replays return `200 OK` + `Idempotency-Replayed: true`; payload mismatch returns `409 IDEMPOTENCY_KEY_CONFLICT`. | Prevents duplicate bookings on network retries without cross-customer data leakage. |
| **Cancellation Policy** | `POST /api/v1/appointments/{id}/cancel` is idempotent (`200 OK`, preserves original `CancelledAtUtc`), releases bay/technician/vehicle capacity immediately, and rejects cancelling appointments that have already started (`409`). | Preserves audit history while safely freeing capacity for future slots. |
| **Client Layer Stub** | Because this submission implements the **Backend** layer, the client layer is represented by interactive **OpenAPI / Swagger UI**, `scripts/demo.http`, and copy-paste `cURL` examples backed by deterministic seeded IDs. | Enables immediate zero-setup verification by reviewers. |

---

## 3. Architecture Diagram

```mermaid
flowchart LR
    Client["Client / Swagger UI / demo.http / cURL"]

    subgraph API["ServiceScheduler.Api (.NET 8 Vertical Slice + Pure Domain)"]
        MW["Middleware & Filters\n(Sanitized Correlation ID, Serilog JSON,\nValidationFilter, Global ProblemDetails Handler)"]
        SLICE["Vertical Slice Endpoints (Minimal APIs)\n- Features/Availability/CheckAvailability\n- Features/Appointments/Book, Get, List, Cancel\n- Features/ReferenceData/GetReferenceData"]
        DOM["Pure Domain Core (Zero EF/HTTP Dependencies)\n- TimeSlot, BusinessHoursPolicy\n- ResourceMatcher (Load + Skill Scarcity)\n- SuggestedSlotFinder (UTC-step DST-safe)"]
        INFRA["Infrastructure\n- AppDbContext + Migrations + Deterministic DbSeeder\n- SchedulingQueries (shared read projections)\n- OpenTelemetry Metrics & ActivitySource"]
    end

    subgraph DB["PostgreSQL 16"]
        TABLES["Normalized Tables (9 tables + CHECK constraints)"]
        LOCK["Transaction Advisory Lock\npg_advisory_xact_lock (SHA-256 int64, lock_timeout=5s)"]
        GIST["3 GiST Exclusion Constraints\n(Bay, Technician, Vehicle WHERE status='Confirmed')"]
    end

    subgraph OBS["Observability Outputs"]
        LOGS["PII-Free Structured JSON Logs"]
        METRICS["Prometheus Endpoint (/metrics)"]
        HEALTH["Liveness (/health/live) & Readiness (/health/ready)"]
    end

    Client -->|HTTP / JSON| MW
    MW --> SLICE
    SLICE --> DOM
    SLICE --> INFRA
    INFRA -->|Parameterized SQL + Transactions| TABLES
    TABLES --- LOCK
    TABLES --- GIST
    MW --> LOGS
    INFRA --> METRICS
    MW --> HEALTH
```

---

## 4. Component Roles

| Component | Responsibility |
| :--- | :--- |
| **Middleware & Filters** | Sanitizes/propagates `X-Correlation-ID`, logs PII-free HTTP telemetry, runs FluentValidation via `ValidationFilter<T>`, and maps all domain/PostgreSQL/HTTP exceptions into consistent RFC 7807 `ProblemDetails`. |
| **Vertical Slice Endpoints (`Features/`)** | Thin Minimal API endpoints grouped by feature. Each file owns its route, request/response contract, validator, and orchestration flow with minimal cross-file jumping. |
| **Pure Domain Core (`Domain/`)** | Encapsulates business rules with zero EF Core or ASP.NET Core dependencies: `TimeSlot` overlap math, timezone/DST-safe `BusinessHoursPolicy` (using .NET 8 `TimeProvider`), `ResourceMatcher` (load-balancing + skill scarcity), and UTC-stepping `SuggestedSlotFinder`. |
| **Persistence & Migrations (`Infrastructure/Persistence/`)** | EF Core 8 `AppDbContext`, strict `CHECK` constraints, partial B-Tree indexes, `btree_gist` extension + 3 `EXCLUDE USING gist` constraints, shared `SchedulingQueries`, and idempotent deterministic `DbSeeder` with startup retry backoff. |
| **Observability (`Infrastructure/Observability/`)** | Custom `System.Diagnostics.Metrics` (`SchedulerMetrics`), `ActivitySource` tracing (`TraceId` exposed on responses and error payloads), Prometheus `/metrics`, and split liveness/readiness health endpoints. |

---

## 5. Data Flow & Concurrency Protection

```mermaid
sequenceDiagram
    autonumber
    participant C as Client
    participant API as BookAppointment Endpoint
    participant DOM as Pure Domain Policies
    participant PG as PostgreSQL 16

    C->>API: POST /api/v1/appointments (+ optional Idempotency-Key)
    API->>API: Validate DTO, Idempotency-Key & Whole-Minute UTC TimeSlot
    API->>PG: Fast-path check (CustomerId, IdempotencyKey)

    alt Key already exists
        API-->>C: 200 OK (Idempotency-Replayed: true) or 409 IDEMPOTENCY_KEY_CONFLICT
    end

    API->>PG: Load Dealership (Hours/Bays/Techs), Customer, Vehicle, ServiceType
    API->>API: Verify Vehicle Ownership (400) & Dealership Capability (422)
    API->>DOM: BusinessHoursPolicy.Validate (Future, <=90d, Open Day/Hours in local TZ)

    API->>PG: BEGIN TRANSACTION + SET LOCAL lock_timeout = '5s'
    API->>PG: SELECT pg_advisory_xact_lock(SHA256("service-scheduler:booking:v1:{dealership}:{localDate}"))
    API->>PG: Re-check Idempotency-Key + Load Confirmed Appointments (dealership OR vehicle, +/-24h UTC)
    API->>DOM: ResourceMatcher.FindAvailableResources (Bay + Tech + Vehicle overlap, Load & Skill Scarcity)

    alt No Bay, No Tech, or Vehicle Already Booked
        API->>PG: ROLLBACK (release lock immediately)
        API->>DOM: SuggestedSlotFinder (compute up to 3 snapped 30-min slots in memory)
        API-->>C: 409 Conflict (ProblemDetails + errorCode + suggestedSlots)
    else Resources Available
        API->>PG: INSERT Appointment (guarded by 3 GiST EXCLUDE constraints)
        PG-->>API: COMMIT succeeds
        API-->>C: 201 Created (+ Location header)
    end
```

### Two-Layer Defense-in-Depth Against Double-Booking
1. **Layer 1 — Deterministic Transaction-Scoped Advisory Lock:**
   - Computes a process-independent 64-bit integer via `SHA-256("service-scheduler:booking:v1:{dealershipId:N}:{localDate:yyyy-MM-dd}")` (avoiding .NET's per-process randomized `string.GetHashCode()`).
   - Serializes concurrent booking attempts for the **same dealership and local calendar day** for only ~2–5ms (all static validation happens *outside* the lock), while bookings at different dealerships or dates run fully in parallel.
   - Protected by `SET LOCAL lock_timeout = '5s'` + end-to-end `CancellationToken` propagation so slow/stuck transactions fail fast with `503 Service Unavailable (SCHEDULER_BUSY)` instead of exhausting the connection pool.
2. **Layer 2 — Three Database GiST Exclusion Constraints (`btree_gist`):**
   - `excl_appointments_service_bay_time`: prevents overlapping `Confirmed` bookings on the same `service_bay_id`.
   - `excl_appointments_technician_time`: prevents overlapping `Confirmed` bookings on the same `technician_id`.
   - `excl_appointments_vehicle_time`: prevents overlapping `Confirmed` bookings on the same `vehicle_id` even **across different dealerships** (where advisory lock keys differ).
   - Any `SQLSTATE 23P01` violation is mapped by exact `ConstraintName` to `NO_BAY_AVAILABLE`, `NO_TECHNICIAN_AVAILABLE`, or `VEHICLE_ALREADY_BOOKED` (`409 Conflict`).
   - Any `SQLSTATE 23505` idempotency race rolls back the aborted PostgreSQL transaction first (preventing `25P02 in_failed_sql_transaction`), clears `ChangeTracker`, and resolves cleanly against the committed row.

---

## 6. Data Model (ERD)

```mermaid
erDiagram
    DEALERSHIP ||--o{ DEALERSHIP_OPERATING_HOUR : has
    DEALERSHIP ||--o{ SERVICE_BAY : has
    DEALERSHIP ||--o{ TECHNICIAN : employs
    DEALERSHIP ||--o{ APPOINTMENT : hosts
    CUSTOMER ||--o{ VEHICLE : owns
    CUSTOMER ||--o{ APPOINTMENT : books
    VEHICLE ||--o{ APPOINTMENT : receives
    SERVICE_TYPE ||--o{ APPOINTMENT : defines
    SERVICE_BAY ||--o{ APPOINTMENT : assigned_to
    TECHNICIAN ||--o{ APPOINTMENT : assigned_to
    TECHNICIAN ||--o{ TECHNICIAN_SKILL : holds

    DEALERSHIP {
        guid id PK
        string name
        string time_zone_id
    }
    DEALERSHIP_OPERATING_HOUR {
        guid dealership_id PK,FK
        int day_of_week PK
        time open_time "nullable if closed"
        time close_time "nullable if closed"
        bool is_closed
    }
    SERVICE_BAY {
        guid id PK
        guid dealership_id FK
        string bay_number
        string bay_type
        bool is_active
    }
    TECHNICIAN {
        guid id PK
        guid dealership_id FK
        string full_name
        bool is_active
    }
    TECHNICIAN_SKILL {
        guid technician_id PK,FK
        string skill_code PK
    }
    SERVICE_TYPE {
        guid id PK
        string code UK
        string name
        int duration_minutes
        string required_skill
        string required_bay_type
    }
    APPOINTMENT {
        guid id PK
        guid dealership_id FK
        guid customer_id FK
        guid vehicle_id FK
        guid service_type_id FK
        guid service_bay_id FK
        guid technician_id FK
        timestamptz start_time_utc
        timestamptz end_time_utc
        string status "Confirmed | Cancelled"
        string idempotency_key "UK per customer"
        string idempotency_request_hash
        timestamptz created_at_utc
        timestamptz cancelled_at_utc
    }
```

---

## 7. Technology Choices & Architectural Decision Records (ADR)

### Technology Stack

| Layer | Technology | Justification |
| :--- | :--- | :--- |
| **Runtime / API** | **.NET 8 (LTS) — ASP.NET Core Minimal APIs** | Strong static typing, built-in `TimeProvider` for deterministic clock tests, native `IExceptionHandler` (`ProblemDetails`), low overhead, LTS stability. |
| **Code Structure** | **Vertical Slice (`Features/`) + Pure Domain Core (`Domain/`)** | Keeps each feature readable in one file while keeping core rules 100% pure and testable in `<1s` with zero DB/HTTP dependencies. |
| **Database** | **PostgreSQL 16 + `btree_gist`** | Native `tstzrange`, GiST exclusion constraints, partial B-Tree indexes, and transaction-scoped advisory locks keep concurrency control and persistence in one ACID store. |
| **ORM / Migrations** | **EF Core 8 + Npgsql** | Strongly-typed queries, explicit migrations for GiST/CHECK constraints, clean parameterized SQL interop. |
| **Validation** | **FluentValidation + `IEndpointFilter`** | Declarative request validation applied uniformly across Minimal API endpoints. |
| **Testing** | **xUnit + FluentAssertions + Testcontainers.PostgreSql** | Fast pure unit tests + real PostgreSQL 16 integration tests proving GiST constraints, DST, idempotency, and 10x concurrent booking safety. |

### Alternatives Considered & Trade-offs

| Alternative Evaluated | Why Not Chosen for v1 |
| :--- | :--- |
| **SQLite / In-Memory DB** | File-level write locks cannot demonstrate realistic multi-instance concurrency control or GiST range exclusion. |
| **15-Min Discrete Slot-Bucket Ledger (`UNIQUE` table)** | Forces rigid 15-min duration alignment, amplifies DB rows (12–48 rows per booking), requires deadlock-safe insert sorting and bounded optimistic retry loops to prevent false conflicts. |
| **DDD `DealershipDaySchedule` Aggregate + OCC (`Version`)** | Suffers from cold-start upsert race conditions, OCC retry storms under 10x contention, and cannot enforce cross-dealership vehicle uniqueness. |
| **Redis Distributed Lock + Read Cache** | TTL-based locks can expire during GC pauses (causing double-booking without fencing tokens) and introduce dual-write cache staleness plus extra infrastructure for v1. |
| **PostgreSQL `SERIALIZABLE` (SSI)** | Triggers page-level false-positive `40001` aborts under load, requires retry loops + `ChangeTracker.Clear()`, and still needs GiST constraints for non-serializable writers. |
| **Row-Level `SELECT ... FOR UPDATE / SKIP LOCKED`** | `SKIP LOCKED` produces false `409`s across non-overlapping times on the same bay; `FOR UPDATE` locks master tables (`service_bays`, `technicians`), risking deadlocks with admin updates. |

---

## 8. Observability & PII / GDPR Hygiene

1. **PII-Free Structured Logging (Serilog Compact JSON):**
   - Logs contain `Timestamp`, `Level`, `CorrelationId`, `TraceId`, `RequestPath`, `StatusCode`, `ElapsedMs`, and **opaque IDs only** (`AppointmentId`, `DealershipId`, `CustomerId`, `VehicleId`, `ServiceBayId`, `TechnicianId`, `ServiceTypeCode`).
   - **GDPR / PII Hygiene:** Customer `FullName`, `Email`, `Phone`, and `Vehicle.Vin` are **never** written to application logs.
   - Incoming `X-Correlation-ID` headers are sanitized (`[a-zA-Z0-9._-]`, max 64 chars) to prevent header/log injection.
2. **Metrics (OpenTelemetry + Prometheus `GET /metrics`):**
   - Standard ASP.NET Core HTTP request count and latency histograms.
   - Custom business metrics via `System.Diagnostics.Metrics`:
     - `scheduler.appointments.created` (`scheduler_appointments_created_total`, tagged by `service_type`)
     - `scheduler.appointments.conflicts` (`scheduler_appointments_conflicts_total`, tagged by `reason`)
     - `scheduler.appointments.cancelled` (`scheduler_appointments_cancelled_total`)
     - `scheduler.availability.check.duration` (histogram in ms)
3. **Tracing (`ActivitySource` + W3C `TraceId`):**
   - Automatic ASP.NET Core trace spans + custom spans (`BookAppointment`, `CheckAvailability`, `CancelAppointment`). `TraceId` is attached to every log entry and `ProblemDetails` error response. In production, adding an OTLP exporter sends traces to Jaeger/Tempo/Application Insights without changing business code.
4. **Health Checks:**
   - `GET /health/live`: Process liveness probe (no external dependency check).
   - `GET /health/ready` (and alias `GET /health`): Readiness probe verifying live PostgreSQL connectivity.

---

## 9. Building for the Future (Scalability, Reliability & Operations)

- **Horizontal Scaling:** The API is 100% stateless. Multiple replicas can run safely behind a load balancer because locking and GiST constraints live in PostgreSQL.
- **Database Index Coverage (Zero Sequential Scans):**
  - Partial B-Tree indexes on `appointments (dealership_id, start_time_utc, end_time_utc) WHERE status = 'Confirmed'` and `(vehicle_id, start_time_utc, end_time_utc) WHERE status = 'Confirmed'`.
  - Composite B-Tree index on `(dealership_id, start_time_utc, id)` for deterministic pagination.
  - Partial unique index on `(customer_id, idempotency_key) WHERE idempotency_key IS NOT NULL`.
  - 3 GiST exclusion indexes on bay, technician, and vehicle time ranges.
- **Production Migrations:** Startup `Database.MigrateAsync()` is gated behind `Database:AutoMigrate` (`true` for zero-setup Docker demo; set `false` in production and execute migrations as a dedicated CI/CD init job before rolling out pods).
- **Future Enhancements (Explicitly Out of Scope for v1):**
  - Authentication/Authorization (OAuth2/OIDC JWT), Transactional Outbox for SMS/Email/DMS notifications, Technician shift/leave calendars, Appointment rescheduling, and short-TTL read replicas/caching for high-volume `GET /availability` traffic.

---

## 10. How GenAI Assisted in the Design Phase

GenAI (Google Antigravity) was used as an **adversarial architecture reviewer** across iterative design & red-team passes rather than accepting the first generated blueprint:

1. **Architecture Convergence:** Evaluated 6 distinct concurrency and design paradigms (Layered + GiST, 15-min Slot-Bucket Ledger, DDD Aggregate + OCC, Redis Distributed Lock, PostgreSQL `SERIALIZABLE`, and `FOR UPDATE / SKIP LOCKED`) before selecting Vertical Slice + Pure Domain + Advisory Lock + 3 GiST Constraints.
2. **Subtle Engineering Traps Caught Before Coding:**
   - Replaced .NET's randomized `string.GetHashCode()` with deterministic **SHA-256 `Int64`** lock keys for multi-replica safety.
   - Added a **3rd GiST exclusion constraint on `vehicle_id`** and expanded overlap queries to `(dealership_id = @d OR vehicle_id = @v)` so cross-dealership vehicle conflicts are caught in both `GET /availability` and `POST /appointments`.
   - Enforced `RollbackAsync()` before re-querying on `23505` idempotency races to prevent PostgreSQL `25P02 (in_failed_sql_transaction)`.
   - Handled `55P03 (lock_not_available)` directly from `PostgresException` (not wrapped in `DbUpdateException`), enforced whole-minute UTC normalization to prevent Npgsql non-zero offset crashes and microsecond truncation drift, and designed UTC-stepping `SuggestedSlotFinder` to stay 100% immune to DST spring-forward/midnight exceptions.
   - Separated `422 SERVICE_NOT_SUPPORTED_AT_DEALERSHIP` from `409 Conflict`, enforced GDPR/PII-free logging, and added a skill-scarcity tie-breaker (`Skills.Count ASC`) to preserve specialist technicians.
3. **Human Ownership:** Every trade-off, scope boundary, and failure-mode decision was explicitly challenged, validated, and owned to keep the system production-grade without over-engineering.

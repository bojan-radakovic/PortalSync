# PortalSync — spec

A small, self-contained demo of reliable browser automation in .NET: a worker takes
"update order status" jobs from a queue and performs them in a web portal that has no
API, using Playwright. The point of the project is the hard parts of production
automation — sessions, retries, duplicate prevention, failure visibility — not the UI.

Work phase by phase. Plan each phase before writing code, keep the code small and
readable, and ask before adding any dependency not listed here.

## Stack

- .NET 10 (LTS) for every project; keep Microsoft, EF Core and Npgsql packages on 10.0.x,
  even though 11.0.x exists
- Playwright for .NET (`Microsoft.Playwright`), Chromium only
- RabbitMQ 4.3 (`rabbitmq:4.3-management`) with `RabbitMQ.Client` 7.x (async API, manual
  acknowledgements)
- PostgreSQL with EF Core 10 (`Npgsql.EntityFrameworkCore.PostgreSQL`)
- `Microsoft.Extensions.Resilience` (Polly-based) for retries
- `Microsoft.AspNetCore.OpenApi` for the API document, `Swashbuckle.AspNetCore.SwaggerUI`
  for the UI only
- OpenTelemetry (`OpenTelemetry.Extensions.Hosting`, `OpenTelemetry.Exporter.OpenTelemetryProtocol`,
  `OpenTelemetry.Instrumentation.AspNetCore`, `Npgsql.OpenTelemetry`), shown in the standalone Aspire
  dashboard (`mcr.microsoft.com/dotnet/aspire-dashboard`)
- `Microsoft.EntityFrameworkCore.Design` and the `dotnet-ef` tool, only to create migrations
- xUnit for tests; `Testcontainers.PostgreSql` and `Testcontainers.RabbitMq` for
  integration tests
- Docker Compose for local runs, GitHub Actions for CI

## Solution layout

```
PortalSync.slnx
src/
  VendorPortal/       ASP.NET Core Razor Pages — the fake portal with no API
  Api/                Minimal API — creates runs, shows status, ops actions
  Worker/             Worker Service — consumes jobs, drives the browser
  Data/               EF Core DbContext, entities, migrations
tests/
  Worker.Tests/       Unit tests
  Integration.Tests/  Worker + RabbitMQ + PostgreSQL + VendorPortal together
  E2E.Tests/          The whole system in Docker Compose, seen from outside
docker-compose.yml
.github/workflows/ci.yml
README.md
```

## Components

### VendorPortal (the target system)

A deliberately simple portal that behaves like a real third-party system.

- `/login` — email + password form, cookie authentication. Session length from config
  `Portal:SessionMinutes` (default 2, fractions allowed), no sliding expiration, so sessions really expire.
- `/orders` — search by order number, shows the current status or "not found".
- `/orders/{number}/edit` — status dropdown and a Save button. After saving, a
  confirmation page shows a confirmation id in an element with
  `data-testid="confirmation-id"`.
- Every page has a marker that never changes between layouts: `data-testid="page-login"`,
  `page-orders`, `page-order-edit`, `page-confirmation`. The worker uses it to tell a
  changed form from a slow or broken page.
- 200 seeded orders in memory, numbered `ORD-0001` to `ORD-0200`, statuses `New`,
  `Processing`, `Shipped`, `Cancelled`. Any status can change to any other. A portal
  restart resets the orders.
- Chaos settings, used to demonstrate failure handling. Environment variables set the
  initial values:
  - `Chaos__FailFirstSaves` (integer, default 0): the first N saves of each order return
    HTTP 500. Deterministic, used by the acceptance criteria and tests.
  - `Chaos__FailureRate` (0–1): share of saves that randomly return HTTP 500, for exploring.
  - `Chaos__FailureMode` (`BeforeSave` or `AfterSave`, default `BeforeSave`): whether the
    500 is returned before or after the change is stored. `AfterSave` simulates a save that
    worked but whose response was lost.
  - `Chaos__DelayMs`: artificial delay on every page.
  - `Chaos__LayoutVersion` (1 or 2): version 2 renames the "Order number" label to
    "Order #" and the "Save" button to "Update", simulating a changed form.
- `GET /chaos` returns the current settings and the number of stored saves per order.
  `POST /chaos` changes the settings at runtime, without a restart that would reset the
  orders, and resets the `FailFirstSaves` counters and the stored-save counts. These
  endpoints are for demos and tests only: the worker never calls them.

### Data

- `Run`: `Id`, `CreatedAt`. Its status is computed from its jobs, not stored:
  - `Running`: at least one job is `Pending` or `InProgress`.
  - `Completed`: every job is `Succeeded` or `Skipped`.
  - `CompletedWithErrors`: all jobs are finished and at least one is `Failed`.
- `Job`: `Id`, `RunId`, `OrderNumber`, `TargetStatus`, `Status`
  (`Pending`, `InProgress`, `Succeeded`, `Skipped`, `Failed`), `Attempts`, `ErrorType`,
  `LastError`, `ConfirmationId`, `TracePath`, `LastPublishedAt`, `ClaimedUntil`,
  `SaveAttemptedAt`, `TimelineId` (the trace of the last time a worker ran it), `UpdatedAt`.
- Unique index on (`RunId`, `OrderNumber`).
- Optimistic concurrency on `Job` using PostgreSQL `xmin`, so a worker that lost its claim
  cannot overwrite a newer result.
- `PortalState`: one row with `IsPaused`, `PausedUntil` (null means until resumed by hand)
  and `ConsecutiveLayoutFailures` (the kill switch / circuit breaker). The migration seeds
  the row.

### Api

- `POST /runs` — body is `{ orders: [{ orderNumber, targetStatus }] }` or `{ count }` (1–200,
  to pick random orders from the seeded range with random target statuses). Rejects a
  missing or unknown status or the same order twice in one request with 400. Creates the run and its
  jobs in one transaction, with `LastPublishedAt` already set, then publishes one persistent
  message per job with `MessageId = JobId`. The Api does not touch the job rows after
  publishing, because a worker may already be updating them. Each publish has 10 seconds,
  because a broker that is low on memory or disk blocks its publishers. Then the Api answers 503.
- `GET /runs/{id}` — run status, counts per job status, plus failed jobs with their error
  type, last error and trace path.
- `POST /jobs/{id}/retry` — resets a failed job to `Pending`, clears its attempts, error and
  `ClaimedUntil`, sets `LastPublishedAt`, and then republishes it. `SaveAttemptedAt` is kept,
  because an earlier save may have worked. Any other status returns 409, an unknown job 404, and
  a failed publish 503.
- `GET /runs` — the 20 newest runs with their status and counts.
- `GET /jobs` — jobs, newest first, in pages. `search` finds a part of an order number, a
  confirmation id or a job id; `status` and `runId` narrow the list. `%` and `_` are plain text.
- `GET /jobs/{id}` — everything about one job. `GET /jobs/{id}/trace` and `/screenshot` send the
  files of a failed job. Their path is built from ids, never from text of a caller. `timelineUrl`
  opens the steps of the job in the telemetry dashboard, when `Telemetry:DashboardUrl` is set.
- `/demo/chaos` — passes the chaos settings on to the fake portal. Exists only when
  `Demo:PortalUrl` is set, because a real portal has nothing like it.
- `GET /portal` — whether the portal is paused, until when, and how many layout failures in a row.
- `POST /portal/pause` and `POST /portal/resume` — manual kill switch. Resume clears
  `IsPaused`, `PausedUntil` and `ConsecutiveLayoutFailures`. It does not retry failed jobs.
- Has no login, so it protects itself from other websites in the same browser: it answers only under
  the names in `AllowedHosts` (this computer), refuses a `POST` that a browser sends from
  another origin with 403, and forbids browsers to show it in a frame of another site. The telemetry
  dashboard has no login either, and answers only under its own names too.
- Applies the database migrations at startup.
- Serves the page at `/`: plain HTML, CSS and JavaScript without a build step or packages. It
  shows the runs, the jobs with search and details, the pause, and buttons for the chaos scenarios.
  It asks the Api once a second, and shows text from the server only as text.

### Worker

#### Consuming

- Consumes queue `order-status-updates` with manual ack. `Worker:MaxParallelJobs`
  (default 3) sets both the prefetch and the channel's `ConsumerDispatchConcurrency`. The
  client default for the latter is 1, which would process jobs one by one whatever the
  prefetch is. No separate semaphore is needed.
- One browser per worker process, a new browser context per attempt.
- While the portal is paused, the worker cancels its consumer and checks `PortalState`
  every few seconds (`Worker:PauseCheckSeconds`, default 3), then subscribes again when the pause ends. Messages wait in the queue,
  so no delayed requeue is needed. A job already in progress finishes. A message delivered
  but not yet claimed goes back to the queue after the consumer is cancelled.
- When the connection, the channel or the consumer is lost, the worker lets running jobs
  finish and connects again. The automatic recovery of the client is off in the worker, because
  it does not notice a deleted queue.

#### Per job

1. If the portal is paused, return the message as described above and stop.
2. Claim the job with one atomic update: set `InProgress` and `ClaimedUntil` where the job
   is `Pending`, or is `InProgress` with an expired `ClaimedUntil`. If no row changes, the
   message is a duplicate or the job is already finished: ack and stop. A job that
   another worker owns is let go too, even when its message was redelivered: keeping it would take
   the place of other jobs, and if the owner is gone, the sweeper brings the job back. Only a
   redelivered message of a job that was released in the same moment is kept and tried again.
3. Create a context from the saved storage state if it exists.
4. Open the order. The session can expire at any point, so after every navigation, including
   the one after Save, look for the `page-login` marker first. If it is there, refresh the
   session (see below) and restart from step 3. If it appears again in the same attempt, fail
   as `SessionError`.
5. Check before acting. If the current status already equals the target:
   - `SaveAttemptedAt` is empty: mark `Skipped`.
   - `SaveAttemptedAt` is set: an earlier save of ours most likely worked but its response
     was lost. Mark `Succeeded` with an empty `ConfirmationId` and log that the result was
     confirmed by reading the status.
6. Store `SaveAttemptedAt`, then save the new status in the portal, read the confirmation id
   and mark `Succeeded`.
7. Ack only after the result is stored in the database.

A job has a hard limit of `Worker:JobTimeoutSeconds` (default 120) for all its attempts, and
a claim lasts longer (`Worker:ClaimSeconds`, default 180), so a running job never loses its
claim. A job that hits the limit fails as `Transient`.

#### Session refresh

- Parallel jobs share one storage state file per worker process. When a session expires, a
  lock lets only one job log in. The others wait, see that the file is newer than the one
  they loaded, and use it instead of logging in again.
- The login runs in its own context without tracing. The state is written to a temporary
  file of its own, readable only by the user, and renamed, so no job reads a half-written file.
- A session file that cannot be read is ignored, which leads to a new login.
- Playwright quotes the typed text in its error messages, so errors from filling in the login
  form are replaced before they reach the log or the database.

#### Error handling

| Type | How it is recognised | What happens |
| --- | --- | --- |
| `Transient` | Network error, HTTP 5xx, a timeout before any page marker appears, or a crashed browser or Playwright driver | Retry, then `Failed` |
| `LayoutChanged` | Page returned 200 and the marker of the expected page is present, but an expected field, option, button or link is missing, disabled, there twice or of another kind. The login form counts too | No retry, counts toward the circuit breaker |
| `OrderNotFound` | The orders page says the order does not exist | No retry |
| `SessionError` | Login form appears again after a refresh, or the login is rejected | No retry |
| `Unexpected` | Anything else | No retry |

- Playwright reports a missing control as a timeout and does not throw on HTTP 5xx, so check
  the response status, then the login marker, then the expected page marker, and only then
  look for controls. The marker can arrive before the rest of the page, so also wait for the
  whole document. Otherwise a slow page looks like a changed one. Names must match exactly, so
  an extra field or button does no harm.
- Retries use exponential backoff and jitter through a resilience pipeline: 3 attempts in
  total (`MaxRetryAttempts = 2`). Every retry starts again from step 3, never from the Save
  click, so an ambiguous save is checked before it is repeated.
- A failed write to the database is not a failure of the job. The worker gives up its claim as
  soon as the database answers, keeps the message and handles it again (see step 2).
- Every final failure marks the job `Failed` with its `ErrorType` and `LastError`, then
  rejects the message without requeue so it goes to the dead-letter queue.
- Circuit breaker: each `LayoutChanged` atomically increases `ConsecutiveLayoutFailures` and
  each successful save resets it. At 3 or more, the portal is paused for 5 minutes
  (`Worker:LayoutPauseSeconds`) with a clear error in the log. It never changes a pause made by
  hand, which has no end.
- When that pause expires, one job at a time tests the portal while the others keep waiting. A
  save ends the pause, a layout failure starts it again, and after any other result the next job
  is the test. The test is a pause that ends with the claim of the job, so a crashed worker
  cannot block it.

#### Recovery

A background sweeper in the worker republishes jobs that would otherwise be stuck. It runs
only while the portal is not paused and picks jobs that are either:

- `Pending`, with a `LastPublishedAt` older than 5 minutes (`Worker:StuckAfterSeconds`): the Api
  stopped between the database write and the publish, or
- `InProgress` with an expired `ClaimedUntil` (a worker crashed), unless a message was published
  after the claim ran out and less than 5 minutes ago.

It looks every `Worker:SweepSeconds` (default 60) and at up to 100 jobs at a time.

For each one it first sets `LastPublishedAt` with an atomic update that repeats these
conditions, and publishes only if the row changed.

It may publish a job that is still waiting in the queue. That is safe, because the claim
turns the extra message into a no-op.

#### Traces, logs and secrets

- Playwright tracing on every attempt after login; keep `traces/{runId}/{jobId}.zip`
  and a screenshot only for a job that fails, from its last attempt. The file is not named after the
  order, because order numbers come from the caller and could point outside the folder.
- A job that runs out of time saves its trace before the browser context closes, because
  closing discards it.
- Structured logging with `RunId`, `JobId` and `OrderNumber` in the log scope.
- Credentials for the portal come from configuration and environment variables, never
  from code.
- The storage state file and the traces are treated as secrets and are git-ignored. Traces
  do not contain the password, but can still contain session cookies and page data, so only the
  user can open the folder. Nothing deletes old traces.

#### Telemetry

- Every job has a trace of its own, from the publish in the Api through the queue to each step in the
  portal. It links to the request that started it. RabbitMQ.Client carries the trace in the message
  headers. A retry or the sweeper starts a new trace.
- Traces and logs are sent only when `OTEL_EXPORTER_OTLP_ENDPOINT` is set. Nothing depends on the
  dashboard: when it is down, the data is lost and the jobs go on.
- An error in a trace has its text only when we wrote it ourselves, because Playwright quotes
  what it typed. Requests that only read, and the regular checks of the worker, are left out.

### RabbitMQ topology

- Exchange `jobs` (direct), queue `order-status-updates`.
- Dead-letter exchange `jobs.dlx` and queue `order-status-updates.dlq`.
- All durable, both queues are quorum queues. Messages are persistent.
- Publisher confirms on, with both `publisherConfirmationsEnabled` and
  `publisherConfirmationTrackingEnabled` set, so a failed publish throws.
- The database is the source of truth. Nothing consumes the dead-letter queue: it is there
  for inspection, and a retry publishes a new message instead of moving the old one.

### Delivery guarantee

Delivery is at least once. Duplicates are handled by the claim, and repeated saves are
avoided by checking the portal status first. This works because setting a status is
idempotent; it would not be enough for actions such as payments. The README must say so.

## Phases and acceptance criteria

### Phase 1 — portal and infrastructure
- Solution and projects created, VendorPortal works by hand in a browser, including `/chaos`.
- `docker-compose.yml` runs PostgreSQL, RabbitMQ (management UI) and VendorPortal, with
  health checks.
- Accept: log in, search an order, change its status and see a confirmation id.

### Phase 2 — happy path and duplicate prevention
- GitHub Actions: build and test on every pull request, extended as tests are added. The tests
  run in groups at the same time (`scripts/test.sh`).
- Data project with migrations, Api `POST /runs` and `GET /runs/{id}`.
- Worker happy path: claim, storage state, check before acting, update, confirmation.
- Integration tests against real RabbitMQ and PostgreSQL containers and VendorPortal on a
  real port.
- Accept:
  - A run with 50 orders ends with all jobs `Succeeded` or `Skipped`, and logs show up to 3
    jobs running at the same time.
  - Integration test: the same job published twice, delivered in parallel, is saved in the
    portal exactly once (checked through `GET /chaos`).

### Phase 3a — retries, sessions and recovery
- Error classification, retries, session refresh, job timeout, dead-lettering, traces,
  sweeper, retry endpoint.
- Accept, with runs of 50 orders:
  - `FailFirstSaves=2`: every job ends `Succeeded` or `Skipped`, and logs show retries.
  - `FailFirstSaves=1` with `FailureMode=AfterSave`: every job ends `Succeeded` or `Skipped`,
    and no order is saved more than once.
  - `FailFirstSaves=3`: jobs that need a change end `Failed` with a trace file and a message
    in the dead-letter queue. After setting it to 0 and retrying one, it succeeds.
  - `Portal__SessionMinutes=1` with a slow run: logs show one login per expiry, not one per
    job, and jobs still succeed.
  - Integration test: a job left `InProgress` with an expired claim, whose save already
    reached the portal, ends `Succeeded` without a second save.

`FailureRate=0.2` is not an acceptance criterion: with 3 attempts, about 0.8% of saves still
fail, so a run of 50 has roughly a one in three chance of at least one failed job.

### Phase 3b — changed form and circuit breaker
- Layout-changed handling, circuit breaker, pause, resume and state endpoints.
- Accept:
  - `LayoutVersion=2`: the first jobs fail as `LayoutChanged` with a trace file, the portal
    pauses, and the remaining jobs stay `Pending`.
  - After switching back to version 1 and calling resume, the remaining jobs finish and the
    run is `CompletedWithErrors`. After retrying the failed jobs, it is `Completed`.
  - A slow portal (`DelayMs`) is never reported as `LayoutChanged`.

### Phase 4 — CI, containers, docs
- Unit tests: error classification, backoff settings, circuit breaker decisions. Write them
  with the code in phases 2 and 3; this phase fills the gaps.
- E2E test: build the images, start the Compose file and check a run, a changed form and a
  recovery over HTTP (`scripts/e2e.sh`). The integration tests already cover the login and update
  flow against a real portal; nothing else covers the images and the Compose file.
- GitHub Actions (started in phase 2): add the unit and E2E tests, code style and
  vulnerable packages, and upload traces as artifacts with short retention when a test fails.
  CI uses test credentials only.
- Worker Docker image based on the .NET runtime image. The driver inside the
  `Microsoft.Playwright` package installs the headless Chromium and its OS dependencies, so the
  versions always match. It is about 1.5 GB; `mcr.microsoft.com/playwright/dotnet` is over 5 GB.
- Api and Worker are added to `docker-compose.yml`. The Worker starts only when the Api is
  healthy, because the Api applies the migrations. `traces/` is mounted to the host, and the
  trace path in the Api is relative, so it is also the path from the root of the repository.
- Accept: on a clean machine with only Docker, `docker compose up` starts everything and the
  README steps reproduce every chaos scenario.
- README: what the project shows, a short recording of a failure and the recovery (since phase 5b on the page),
  a Mermaid architecture diagram, how to run it, the chaos scenarios, design decisions and
  trade-offs (including the delivery guarantee), and what would change on Azure in
  production (Service Bus with dead-letter queues and duplicate detection, Key Vault with
  managed identity, Azure Monitor via OpenTelemetry, Container Apps).

### Phase 5a — page
- The page and the endpoints it needs, as described under Api. No migration: ids are UUIDv7, so
  they already sort by time.
- Integration tests click through a changed form, its trace, the resume and a retry.

### Phase 5b — telemetry and several workers
- One trace follows a job through all services, linked from the job on the page. The E2E test reads it
  from the dashboard, and checks that the password is in neither the traces nor the logs there.
- Two workers share a run. When one is killed, the other goes on with the waiting jobs at once, and
  the jobs of the dead one come back when their claims run out. Nothing is saved twice.
- README: both of these, a CI badge, and a recording of the page and a timeline.

## Out of scope

- Authentication on the Api and on the portal's `/chaos` endpoints. Run locally only.
- More than one target portal.
- Ordering between runs: if two active runs change the same order, the last save wins.

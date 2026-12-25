# PortalSync

[![CI](https://github.com/bojan-radakovic/PortalSync/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/bojan-radakovic/PortalSync/actions/workflows/ci.yml)

Reliable browser automation in .NET. A worker takes "change the status of this order" jobs from a
queue and does them in a web portal that has no API, using Playwright.

Clicking through a portal is the easy part. This project shows the hard parts: what happens when the
portal is slow, returns errors, logs you out, loses an answer or changes its forms, and when your own
worker crashes halfway. The portal is a fake one, included here, that can misbehave on request.

![A changed form pauses the portal, a failed job shows why, the run is finished later, and a timeline shows every step](docs/recovery.gif)

*A real run on the page, and the timeline of one of its jobs. Only the captions are added, and waits are shortened.*

## What it shows

| Problem | What the system does |
| --- | --- |
| The portal returns an error or is slow | Tries again with growing pauses, 3 attempts in total |
| A save worked, but its answer was lost | Looks at the order before saving again, so nothing is saved twice |
| The session expires during a run | One job logs in, the others wait and share the new session |
| The portal changes its form | Stops after 3 such failures and pauses, instead of failing the whole run |
| The worker, its browser or the database goes down | The jobs are picked up again, by the same worker or another one |
| A job fails for good | Keeps a screenshot and a full Playwright trace of the last attempt |
| Nobody knows where the time went | Shows every step of a job on one timeline, from the Api to the save |

## How it works

```mermaid
flowchart LR
    user([You]) -->|start a run, pause, retry| api[Api]
    api -->|jobs| db[(PostgreSQL)]
    api -->|one message per job| queue[[RabbitMQ]]
    queue --> worker[Worker + Chromium]
    worker -->|claim, result| db
    worker -->|log in, search, save| portal[Vendor portal]
    worker -->|traces of failed jobs| traces[/traces/]
    queue -->|failed jobs| dlq[[Dead-letter queue]]
    api & worker -.->|OpenTelemetry| telemetry[Aspire dashboard]
```

1. The Api stores a run with its jobs and publishes one message per job.
2. The worker claims a job with one atomic update. A second copy of the message finds nothing to claim.
3. It opens the order in the portal. If the status is already right, there is nothing to save.
4. It notes that it is about to save, saves, and stores the confirmation id.
5. Only then does it acknowledge the message.

[SPEC.md](SPEC.md) describes every rule in detail.

## Run it

You need Docker with Compose 2.29 or newer, and nothing else.

```bash
cp .env.example .env    # then replace the passwords in .env
docker compose up --build --detach --wait
```

The first start downloads and builds the images, which takes a few minutes. After that:

| | |
| --- | --- |
| PortalSync: runs, jobs, search, traces | http://localhost:5081 |
| The Api behind it | http://localhost:5081/swagger |
| Vendor portal | http://localhost:5080, log in with `PORTAL_EMAIL` and `PORTAL_PASSWORD` |
| Timelines and logs | http://localhost:18888 |
| RabbitMQ | http://localhost:15672, user `portalsync`, password `RABBITMQ_PASSWORD` |

On the page you can start a run, watch it, search all jobs, open a failed one with its screenshot and
trace, and make the portal misbehave. "Show timeline" in a job opens every step of it: the wait in the
queue, each attempt and each page in the portal. Timelines are kept in memory only, so the link of an
older job is empty after the dashboard restarts. Everything below works there too. With commands, start a run of
50 random changes like this:

```bash
curl -X POST localhost:5081/runs -H 'Content-Type: application/json' -d '{"count": 50}'
```

Take the `id` from the answer and look at the result. It is `Completed` after some seconds:

```bash
curl localhost:5081/runs/<id>
```

`docker compose logs --follow worker` shows what the worker is doing. `docker compose down` stops
everything, and `docker compose down --volumes` also deletes the data.

On Linux, set `WORKER_USER` in `.env` as described there, or only root can open the traces.

## Break it

The buttons under "Portal behaviour" on the page switch between most of these. With commands, every
scenario starts a run as above, and this returns the portal to normal:

```bash
curl -X POST localhost:5080/chaos -H 'Content-Type: application/json' -d '{"failFirstSaves": 0, "failureMode": "BeforeSave", "delayMs": 0, "layoutVersion": 1}'
```

### Errors that go away

The first two saves of every order fail:

```bash
curl -X POST localhost:5080/chaos -H 'Content-Type: application/json' -d '{"failFirstSaves": 2}'
```

A run still ends as `Completed`. The log shows the attempts (`trying again in`).

### Errors that stay

```bash
curl -X POST localhost:5080/chaos -H 'Content-Type: application/json' -d '{"failFirstSaves": 3}'
```

The run ends as `CompletedWithErrors`. Each failed job has an error type, a message and a `tracePath`,
which is a file in this folder. Open it at [trace.playwright.dev](https://trace.playwright.dev), which
reads the file in your browser, and step through what the worker saw. A trace can contain session
cookies, so treat a real one as a secret.

Return the portal to normal and retry a failed job with its `id`:

```bash
curl -X POST localhost:5081/jobs/<job id>/retry
```

### A lost answer

The first save of every order works, but the portal answers with an error:

```bash
curl -X POST localhost:5080/chaos -H 'Content-Type: application/json' -d '{"failFirstSaves": 1, "failureMode": "AfterSave"}'
```

The run ends as `Completed`, and `curl localhost:5080/chaos` shows that no order was saved more than
once. The log says `confirmation id none` for these jobs, because the portal never showed it.

### A changed form

Version 2 of the forms has other names for a field and a button:

```bash
curl -X POST localhost:5080/chaos -H 'Content-Type: application/json' -d '{"layoutVersion": 2}'
```

After about 15 seconds the portal is paused. Three to five jobs have failed as `LayoutChanged`, because
some were already running, and the others wait:

```bash
curl localhost:5081/portal
```

The pause lasts 5 minutes, and then one job at a time tests the portal. To go on at once, return the
portal to normal and resume:

```bash
curl -X POST localhost:5081/portal/resume
```

The rest of the run finishes. The jobs that failed before the pause stay failed until you retry them.

### An expired session

Sessions of 12 seconds, and a portal slow enough to need more than one:

```bash
Portal__SessionMinutes=0.2 Chaos__DelayMs=300 docker compose up --detach --wait vendor-portal
```

A run of 50 ends as `Completed`. The log shows one `Logged in` per expired session, not one per job.
`docker compose up --detach --wait vendor-portal` returns to the normal settings.

### A crashed worker

Slow the portal down, start a run and kill the worker in the middle of it:

```bash
curl -X POST localhost:5080/chaos -H 'Content-Type: application/json' -d '{"delayMs": 500}'
docker compose kill worker
docker compose up --detach worker
```

The run goes on. The jobs that were interrupted wait up to 4 minutes: until the claim of the dead
worker ends, because nobody can tell a dead worker from a slow one, and the next check finds them.
No order is saved twice.

### One of two workers crashes

Start a second worker and slow the portal down:

```bash
docker compose up --detach --wait --scale worker=2
curl -X POST localhost:5080/chaos -H 'Content-Type: application/json' -d '{"delayMs": 500}'
```

Start a run, and kill one worker about 10 seconds later:

```bash
docker kill portalsync-worker-1
```

The other worker goes on with the waiting jobs at once. Up to three jobs of the dead one stay
`InProgress` for up to 4 minutes, as above, and then the other worker finishes them too. No order is
saved twice. `docker compose up --detach --wait` returns to one worker.

### Stop everything

`POST /portal/pause` is a switch for people: running jobs finish, new ones wait until
`POST /portal/resume`.

## Decisions and trade-offs

- **Delivery is at least once.** A message can arrive twice and a worker can die between the save and
  the acknowledgement. Claims, and a look at the order before each save, make repeating harmless.
- **This is enough here only because setting a status twice changes nothing.** It would not be enough
  for payments. Those need a key that the other side checks, or a person for the unclear cases.
- **The database is the source of truth, not the queue.** Messages only say which job to look at. A
  sweeper publishes jobs again whose message was lost.
- **A changed form is not retried.** Trying again cannot help and only puts load on the portal. Every
  page has a marker, which tells a changed page from a slow or broken one.
- **Pausing is shared.** The state is one database row, so all workers stop together.
- **A failed job loses nothing.** It stays in the database with its error and its trace, and a retry is
  one request.
- **No outbox.** If the Api stops between storing and publishing, the sweeper repairs that within
  minutes. For this load that is simpler, and good enough.
- **No login on the page, the Api or `/chaos`.** All ports are open on this computer only. Do not
  publish them: the page also gives out traces, which can contain sessions. The Api and the
  dashboard with the timelines answer only under the names of this computer. The Api also refuses changes
  that another website sends, and does not let one show the page in a frame.
- **The page asks once a second.** Pushing changes to it would save little here and needs a connection
  to look after.

## Tests

```bash
scripts/check.sh
```

This checks the style and known vulnerable packages, builds everything, and runs the unit and
integration tests and then the whole system in Compose. It needs only Docker and does not touch the
services or data of a running system. GitHub Actions does the same for every pull request, and keeps
the traces for 5 days when a test fails.

The integration tests use a real browser, PostgreSQL and RabbitMQ. They cut connections, kill the
browser and stop workers in the middle of a job.

## In production on Azure

| Here | There | Why, and what changes |
| --- | --- | --- |
| RabbitMQ | Service Bus | Dead-letter queues are built in. Duplicate detection drops messages with a known id, so a retry of a job would need a new id. The claim stays necessary |
| `.env` | Key Vault with a managed identity | No passwords in files or in settings |
| Aspire dashboard | Azure Monitor, with the same OpenTelemetry data | Alerts for a paused portal and for dead letters |
| Compose | Container Apps | Workers scale with the length of the queue, up to what the portal allows |
| `traces/` | Blob Storage with an expiry rule | Traces contain sessions, so few people may read them and they are deleted |
| Session in a local file | One per worker | Check first whether the portal allows several sessions of one user |

The Api would also need a login, and the migrations would run as a step of the deployment.

## License

[MIT](LICENSE)

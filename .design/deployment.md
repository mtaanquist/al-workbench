# Deployment

## Target environment

The app runs as two Docker containers (app + Postgres) sitting behind whatever ingress the company uses (Traefik, nginx, etc.). The previous "single container, single volume" posture relaxed in P4.16 — see `architecture.md`. The compose file in the repo (`compose.yaml`) is the canonical deployment shape.

## Dockerfile

A multi-stage build producing a self-contained image:

The repo ships a working `Dockerfile` at the root; that's the canonical build. Key points:

- The image carries the application binaries and embedded `Resources/` only. There is no on-disk seed directory — the singleton system org owns the canonical templates at runtime.
- The app reads `ConnectionStrings__DefaultConnection` to find the database. There is no on-disk DB; persistence is the sibling `db` compose service backed by the `pg-data` named volume.
- Port 8080 inside the container, mapped however the host wants.
- Both base images are pinned by digest (`FROM ...@sha256:...`, with the tag they were resolved from in the comment above each `FROM`), so a rebuild of a given commit produces the same image. Bump them deliberately with `docker buildx imagetools inspect mcr.microsoft.com/dotnet/aspnet:11.0`.
- **The app runs as the non-root `app` user** shipped by the `mcr.microsoft.com/dotnet/aspnet` images. This container clones customer repositories, provisions the AL compiler from NuGet and runs it over that source, and holds the database credentials in its environment, so it does not run as uid 0. The Dockerfile creates and `chown`s the three volume mount points (`/var/lib/aldevtoolbox/{dp-keys,backups,altool}`) before the `USER` line so Docker seeds freshly created named volumes with the right ownership. The compose service additionally drops all Linux capabilities and sets `no-new-privileges`. `read_only: true` is *not* set: the build pipeline stages repository clones and multi-GB `.app` / DVD downloads under `/tmp`, and a tmpfs there would charge all of that to RAM. Existing installs whose volumes were created by the old root image need a one-off `chown` — see *Upgrades* below.

## docker-compose example

The canonical compose file lives at the repo root (`compose.yaml`). It defines two services — `aldevtoolbox` (the app) and `db` (`postgres:18-alpine`) — wired together with a healthcheck-gated `depends_on`. The app reads `ConnectionStrings__DefaultConnection`, which compose builds from `POSTGRES_USER` / `POSTGRES_PASSWORD` / `POSTGRES_DB`. `POSTGRES_PASSWORD` has no default — compose refuses to start without it rather than silently using a well-known one. See `README.md` for the quick-start invocation.

## Environment variables

**`README.md` carries the single table of every variable the app reads** (under *Run in Docker*). That list used to be duplicated here and the two copies drifted, so this document deliberately keeps no second one — document a new variable in the README table only.

The variables that encode a deployment *decision* rather than plumbing are discussed below in prose: `SINGLE_TENANT_MODE` and the `SINGLE_TENANT_*` seeds under *Single-tenant mode*, `PUBLIC_BASE_URL` and `AllowedHosts` under *Public origin and `AllowedHosts`*, and `POSTGRES_PASSWORD` (required, no default) above.

If `ConnectionStrings__DefaultConnection` is unset the app fails to start with a clear error.

## First-run behaviour

On first start against an empty database:

1. EF Core migrations run, creating all tables.
2. The migration seeds the **Default** organisation row and stamps it with `is_system = true` — making it the singleton system org other organisations fork from.
3. The bootstrap admin (from `BOOTSTRAP_ADMIN_*` env vars) is created in the Default org with `is_site_admin = true`.
4. The app starts serving requests.

The Default org's template catalogue starts empty. SiteAdmins author canonical templates via the regular `/admin/templates` pages; other organisations fork them at import time via `TemplateImportService` (wired to the "From the site catalogue" section of `/admin/templates`).

On subsequent starts the app applies any pending migrations and starts serving.

## Single-tenant mode

`SINGLE_TENANT_MODE=1` adapts the app for a company hosting it internally for one organisation. The multi-tenant machinery becomes noise in that shape, so the flag hides and disables it:

- **Storage quotas** — the SiteAdmin "Storage quotas" settings tab and the per-org "Storage" page are removed, the sidebar capacity bar is hidden, the usage-snapshot scheduler is skipped, and `StorageQuotaGuard` never blocks a write (no invisible limits). The quota and storage endpoints 404.
- **Tenant snapshots** — the "Tenant snapshots" tab and its endpoints are removed and `BackupScheduler` skips the per-tenant snapshot loop. The system-level `pg_dump` ("Database" tab) is unaffected and keeps running.
- **Signed-out visitors** — with no product to show a prospective organisation, a signed-out visitor sees only what they may already have a link to. Every page drops the app shell for the bare frame Sealed, Piper and Diff use, with a Sign in button top right; the home page shows only the tools that work without an account; `/docs/mcp` asks for sign-in. Multi-tenant keeps the shell and the full launcher for signed-out visitors.
- **Signup** — the org-name/short-ID fields are hidden and `AccountService` refuses to provision a new organisation. Existing-org onboarding (claimed email domain, admin invite) still works; self-service org creation does not.

What's deliberately kept: the cross-org Site Admin user/audit views and `pg_dump` backups. The lone organisation **is** the Default/system org, so the per-org Administration and template-authoring pages — normally hidden in the system org — are surfaced again, letting that one org manage its own content.

**First-run seeding.** Because self-service org creation is off, the org needs to come up configured. On a fresh database (the same window the bootstrap admin uses) the app reads three optional env vars and applies them to the Default org: `SINGLE_TENANT_ORG_NAME`, `SINGLE_TENANT_ORG_SLUG`, and `SINGLE_TENANT_EMAIL_DOMAINS`. Seeding a domain also flips the org's auto-join-verified-domain-users setting on, so staff who verify an email at that domain join as active users without an admin pre-claiming the domain in the UI. Auto-join applies to the **verified (SMTP) signup path** — with SMTP off, domain-matched signups still land Pending for admin approval. After the first run these vars are ignored (like `BOOTSTRAP_ADMIN_*`); later edits go through `/admin/administration/identity`.

**One-way switch.** Single-tenant is a deployment-time choice. Because the single tenant is the system org and self-service org creation is disabled, there is **no in-place path back to multi-tenant** — if you need multi-tenant later, stand up a fresh installation. This is intentional: we don't carry a single→multi migration path.

The flag is read once at boot (an immutable singleton, like the scheduler opt-outs); flip it and restart.

## Backups

The entire state of the app is in the Postgres database in the `pg-data` named volume. Back this up.

Backup is `pg_dump -Fc` against the `db` service. M18 ships a built-in backup hosted service that runs `pg_dump` on a schedule and writes to `/var/lib/aldevtoolbox/backups`; until then, an external cron job is the simplest robust approach. The in-app "Export to TOML" remains useful for human-readable snapshots of the catalogue, but it does not capture audit history.

**A full restore fails closed (#1321).** The in-place restore reads the whole dump with `pg_restore` (and checks its size against the row) before it touches anything, and refuses a file that does not read cleanly. If the restore still fails once the schema is dropped, the app does not reopen: maintenance mode is held on, the schema is migrated and the backup inventory put back so the backups page still works, and the inventory from before the failure is kept in memory so the next successful restore puts back the full list. While the hold is on, "Take a backup now" and the per-organisation "Back up now" are disabled and the services refuse them: the database they would copy is empty or half-loaded, and the retention prune after them would delete good backups to make room (#1610). The restore takes the backup lock before it checks the file, not after, so a scheduled backup's prune cannot delete the file between the check and the drop. Deleting a backup or a per-organisation snapshot takes the same lock, and so does taking a per-organisation snapshot, whose read runs on a connection of its own that the wait below cannot see; during a restore both are refused with a "try again" message (#1628). Background work built on the worker bases stays off the database while it is replaced (#1538). Once maintenance mode is on, no `PolledScheduler` tick starts and no `QueueDrainWorker` picks up a new job; ticks and jobs already running are counted, and the restore waits up to a minute for them to finish before the drop, refusing (site reopened, nothing changed) if they have not. Jobs still queued do not hold it up: the restore epoch moves on once the database has been dropped, and the import, build and discovery queues then drop anything queued under the old epoch, as does a worker holding a job it took just as the restore began. The delivery, environment-refresh and GitHub webhook workers keep their own policy (hold back for the scheduler to offer again; the webhook worker holds the delivery itself until the site reopens and then counts it, rather than putting it back on a queue the endpoint may have filled, #1599): a job they started while the site was open is counted, and one they pick up during maintenance only defers and is not. An uploaded ZIP or C/AL export whose import job a restore drops has its staged file deleted with it. While maintenance mode is on, a webhook delivery that finds no secret configured gets a 503 rather than a 401, since the settings row may not be loaded yet and GitHub resends only the 503. The off-site download worker (`OffsiteRestoreWorker`) is counted the same way for each download it starts while the site is open, so a restore waits for a download in progress and refuses if it does not finish; a download it picks up during a restore waits until the site reopens. While a failed restore holds the site closed it runs anyway, uncounted and allowed past the database guard, because pulling a good backup from the bucket is how the SiteAdmin recovers from that state (#1597); once the file is on disk it releases its count, and its final `backups` / `per_tenant_backups` insert then waits for the backup lock, which a restore holds from before it reads the backup inventory until it has put it back: a restore that began during the last stretch goes ahead rather than refusing, and a downloaded row never lands inside a restore (#1579). Feeders that queue jobs read from the database earlier (the resumed and backfill imports) stamp them with the epoch they were read under and stop once it moves. The upgrade worker sweeps a table rather than a queue; it does not start a sweep while maintenance mode is on, and a sweep already running is counted like a drain-worker job, so the restore waits for it or refuses (#1579). A refused restore names what was still running, in words rather than worker names, and the log line lists the workers. Open interactive pages are covered at two points (#1571). First, the circuit handler in front of every circuit event drops new events from anyone but a SiteAdmin once maintenance mode is on and reloads the page, which lands on the maintenance page. That alone is not enough, because the hook only sees a click handler up to its first await: a Build click made just before the restore keeps running after it. So, second, `MaintenanceDatabaseGuard` sits on every `AppDbContext` command. While the site is open it counts each command on the same active-jobs counter from send to completion (a query until its reader is disposed), so the restore waits for a command in flight. Once maintenance mode is on it refuses commands, with these exceptions: the restore itself and a background job counted before the restore began (it is allowed to finish) may read and write; a request that arrived during maintenance may read but not write, because authentication and the gates ahead of the maintenance page read the database to get there, but a write on the way (a token refresh, a first Microsoft sign-in) must not land; and a SiteAdmin on the SiteAdmin console (a `/site-admin` request, or a circuit showing a `/site-admin` page) may read and write, uncounted, so a console save during the restore can still collide with it. The OAuth authorization, token, revocation, introspection and end-session endpoints and the Microsoft sign-in callback, which are handled inside authentication (the authorization request writes the client-metadata row there, #1598), answer 503 before it runs, as does `/mcp`, whose bearer check would otherwise answer 401 ahead of the gate; and a personal access token is not validated during maintenance (that writes its last-used time). A read is classified conservatively: one `SELECT` with comments stripped, no row locks, no `INTO`, and none of the state-changing functions (sequences, advisory locks, settings, notifications, large objects). The guarantee is per command, not per operation. Something that sent its first command before the restore began, and has no allowance, has its later async commands held rather than refused (#1599): each waits for the site to reopen, for no longer than the restore's own wait for running jobs plus 30 seconds, then runs if the restore was refused or failed before the drop. Once the restore goes ahead with the drop, held commands are refused at once (each holds a pooled connection the restore may need), as they are if the restore replaced the database; after that refusal the rest of that work's commands are refused too, so its failure handling does not write into the restored database. A command inside an open transaction is still refused at once, because its locks would hold up the drop, and so is a synchronous command, which would block its thread. Saving more than one row opens a transaction of its own, so it is refused rather than held, and the work's failure handling, which runs after the rollback, is held like anything else. So a refused restore leaves no release showing as importing. Add modules puts its release back to ready, a Retry's single-row steps carry on, and an upload whose save is refused ends failed, and can be retried. A request whose command is refused gets the maintenance page and its Retry-After, not an error page; the strong-auth gate does not read the users table during maintenance at all. A SiteAdmin's console event keeps its exemption in any DI scope its work opens (#1599). Pages left open during a restore that poll on a timer get errors on those reads until the site reopens. Commands sent on a raw connection outside EF are not seen. This covers background work in this process only: work running inside a request (a SiteAdmin's own, or a single-file import) and `BackgroundService`s not built on the two bases are not counted, and a second container on the same database is not seen at all. Imports and builds the dump itself caught part-way have no job behind them after the restore; the startup reconcile marks them, so the success notice asks the SiteAdmin to restart. Only a successful restore, or a process restart, lifts the hold. Operator steps are in `docs/operator-runbook.md`, "In-place restore".

## Upgrades

Standard:

1. Build new image.
2. Stop container.
3. Start new container against the same volume.

Open pages ride through it. When the app is told to stop it asks every open interactive page to pause (`CircuitShutdownPause`, up to five seconds, inside Docker's ten-second stop grace). A paused page shows "AL Workbench is restarting" and, for about two minutes, keeps trying to resume once `/readyz` answers again. The page then picks up on the new container at the same address without a full reload; its components start fresh, so anything typed and not saved is lost, as it would be with a reload. Resuming needs the Data Protection key ring that paused the page, so it depends on `app-keys` surviving the upgrade like everything else does. A page that could not pause in time, or did not come back within the two minutes, falls back to the reconnect dialog or the Resume button, as before (#1763).

### Upgrading an install that ran as root (one-off)

Named volumes created by an older image are owned by `root`, and the non-root app cannot write to them. Do the one-off chown after pulling the new image and before starting it:

```bash
docker compose down
docker run --rm \
  -v aldevtoolbox_app-keys:/v/dp-keys \
  -v aldevtoolbox_app-backups:/v/backups \
  -v aldevtoolbox_app-altool:/v/altool \
  alpine chown -R 1654:1654 /v/dp-keys /v/backups /v/altool
docker compose up -d
```

(`1654` is the `app` uid/gid in the .NET images; the volume names carry the compose project prefix — check `docker volume ls` if yours differs. The `app-altool` contents are disposable, so deleting that volume instead is also fine.)

Migrations run on startup. If a migration is destructive (drops a column, etc.), back up first. Migration testing in CI against a copy of the production DB is a good practice but not required for v1.

## Monitoring

The app exposes three operator endpoints (wired in `Program.cs`):

```csharp
app.MapHealthChecks("/healthz", new HealthCheckOptions {
    Predicate = check => check.Tags.Contains("healthz")
});
app.MapHealthChecks("/readyz", new HealthCheckOptions {
    Predicate = check => check.Tags.Contains("readyz")
});
```

- `/healthz` — liveness: `200` when the database is reachable **and** the Data Protection key ring round-trips; `503` otherwise. The Dockerfile `HEALTHCHECK` polls this.
- `/readyz` — readiness: only green once startup work (migrations + first-run seed + bootstrap admin) has finished. Gate reverse-proxy traffic on it.
- `/healthz/workers` — background-worker liveness (imports, schedulers): `200` while every registered worker is beating, `503` when one is stalled. Deliberately separate from `/healthz` so a slow background job never triggers a container restart — wire it to alerting, not to the `HEALTHCHECK`.

## Logs

Standard ASP.NET Core logging to stdout. Whatever log aggregation the company uses (Loki, ELK, Datadog) picks them up via Docker logs.

Recommended log levels:

- `Microsoft`: Warning
- `Microsoft.EntityFrameworkCore`: Warning (Information if debugging migrations)
- `AlWorkspaceBuilder`: Information

### Stored logs

A copy of every line at Information and up also goes to the `app_log_entries` table, so a SiteAdmin can read it on `/site-admin/logs` instead of on the host. The container log stays the complete record; the stored copy is a convenience with these limits:

- **What is kept.** A SiteAdmin chooses on Settings → Logs how many days to keep (1 to 30, default 7) and the least severe level kept (everything, warnings and errors, errors only, or nothing; default everything). Debug and Trace are not offered, because the logging configuration drops them before any provider sees them. The HTTP client's per-request lines (`System.Net.Http.HttpClient.*`) are stored from Warning up only: four Information lines per request would fill the table during a build while the container log keeps them anyway. Both apply on save without a restart.
- **Worker tagging.** `PolledScheduler`, `QueueDrainWorker`, `OffsiteRestoreWorker` and `UpgradeActionWorker` enter `WorkerLogScope` for their whole loop, so a line logged by any service a worker calls is stored against that worker's heartbeat name. Lines from web requests and startup carry no worker. The page shows warnings and errors from every source by default, so a failure in a web page is found without changing the filter (#1766); the workers page links to background work only.
- **How it is written.** `StoredLogProvider` only formats and queues each line on a bounded in-memory queue (20,000 lines). `StoredLogWriter`, a `PolledScheduler`, copies the queue to the table every two seconds with a binary `COPY` on its own connection, and once an hour deletes lines past the retention in slices. A batch that fails is held and tried again on the next poll (for about a minute), so a database restart loses nothing the queue can hold meanwhile. When the queue is full, lines are dropped and counted, never waited on, so logging cannot slow the work it describes; the page says how many were dropped since the app started. A sweep deletes at most five slices per poll and carries on over the next polls, so lowering the retention never stalls writing. The page's worker filter matches exact names and the level filters have their own index; a text search stops after 15 seconds and asks for a narrower time range. A full restore empties the table, since the dump leaves its rows out, so lines from before a restore are only in the container log. The writer's own category is never stored, so a failing insert cannot feed itself. Like every scheduler it skips its polls while a restore runs, and `DISABLE_STORED_LOGS=1` turns it off.
- **Backups leave the rows out.** `pg_dump` runs with `--exclude-table-data=app_log_entries`: the table is restored empty. Stored logs are diagnostic, worth nothing after a restore, and at Information level can outgrow the rest of the database, so carrying them in every local and off-site copy would cost more than they are worth. The settings tab shows the table's current size on disk.

## Resource sizing

This is a small tool. The app container needs ~256MB RAM and 0.5 CPU; the Postgres container at this load is comfortable in 512MB / 0.5 CPU. The expected steady state is dozens of templates per organisation and a few thousand audit log rows.

Builds are the other exception, and the one to size for once there are many pipelines. Project and pull request builds run "Pipeline builds that run at once" at a time (Site administration → Settings → Builds; empty means `OE_BUILD_CONCURRENCY`, default `2`), on their own queue, apart from release imports. Requests a person is waiting on (Build, Retry, pull request checks) start first, then builds on push, then the nightly preview checks; a pipeline's builds against one Business Central version run one at a time, in order. Each running build wants roughly one CPU for the compiler and about 1 to 1.5 GB of memory for the compile and the Object Explorer ingest, and the database takes the ingest's writes. So scaling builds is three settings changed together, not one: raise the build setting (it applies at once, no restart; lowering it lets running builds finish), raise the app container's `cpus` / `memory` limits in `compose.yaml` to match (it ships with 4 CPUs and 4 GB, which suits the default of 2), and give the `db` service more CPU and memory (with `shared_buffers` / `work_mem`) as the concurrency grows. A bigger VM alone changes nothing until those limits move. The settings tab shows the processors (logical ones, so each hyperthread counts) and memory the container has and recommends max(1, min(processors - 1, memory in GB)); it never sets the value itself. Saving a new value above it, or starting with one, logs a warning. While builds run, `BuildResourceMonitor` compares the container's cgroup readings every 30 seconds (`cpu.pressure` / `memory.pressure`; `cpu.stat` throttling; `memory.current` less `memory.stat`'s `inactive_file` against `memory.max`; `memory.events` OOM kills; never the host-wide `/proc/pressure`, which would blame other containers' load) and warns, at most every 15 minutes, when builds waited for a processor or ran out of allowed processor time 80% of the time with more running than recommended (a compiler keeps every processor busy on its own, so waiting at or below that is normal), waited for memory 10% of the time, used 90% of the memory limit, or had a process killed, including a kill that ended the last running build (#1169). The latest warning since the app started shows on the Builds tab. Advice only; it never changes the limit. `DISABLE_BUILD_RESOURCE_MONITOR=1` turns it off. Stay on one app instance: the build queue, the schedulers and the startup reconcile all assume they are the only copy.

The other exception is Object Explorer at full-catalogue scale. The find-references / dependency queries walk the recursive release-ancestry chain and hash-join `oe_module_references`, which pushes Postgres into a **parallel** plan. Parallel workers allocate dynamic-shared-memory segments in `/dev/shm`, and Docker's default 64MB `/dev/shm` is too small — the query aborts with SQLSTATE `53100` ("could not resize shared memory segment ... No space left on device"). This is `/dev/shm` exhaustion, not the `pg-data` volume filling up. `compose.yaml` therefore sets `shm_size: 256mb` on the `db` service; any other deployment shape (Kubernetes, a hand-rolled `docker run`) must do the equivalent — mount a `/dev/shm` of at least ~256MB — or those queries will fail under load.

## TLS

The container should *not* terminate TLS itself. Run it behind a reverse proxy (Traefik, nginx, Caddy) that handles certificates. Set `app.UseForwardedHeaders()` to handle the `X-Forwarded-Proto` header so cookies get the `Secure` flag correctly.

For operators who don't already run an ingress, `compose.yaml` ships an **optional, commented-out `caddy` service** (with a `Caddyfile` at the repo root) that fronts the app on 80/443 and provisions Let's Encrypt certificates automatically — uncomment it, set `SITE_ADDRESS` + `ACME_EMAIL`, and uncomment the `caddy-data` / `caddy-config` volumes. It's a convenience, not a new fence: bring-your-own Traefik/nginx is unchanged, and the app still terminates HTTP only. Caddy preserves the inbound `Host` header and sets `X-Forwarded-Proto`, so request-derived absolute URLs (email links, OAuth issuer) resolve to the public `https://` domain with no extra config; passkeys still need `Auth__WebAuthn__RpId` / `OriginsCsv` set to that domain. See `README.md` → "HTTPS with Caddy (optional)".

### Compression

The app serves its stylesheets and scripts precompressed, but not its pages; the reverse proxy should compress those. The shipped `Caddyfile` does it with `encode zstd gzip`, and a bring-your-own proxy needs the equivalent (nginx `gzip on` with `gzip_proxied any`, Traefik's `compress` middleware). It matters most on a slow connection: in production `/repositories` was 527 kB of HTML and went to 38 kB (#2006). Nearly all of that page is markup repeated on every row, so compressing it takes away most of what trimming the markup would.

Compressing signed-in pages over HTTPS is what the BREACH attack needs. It also needs another site to make the browser send many signed-in requests with text of its choosing. The sign-in cookie is `SameSite=Lax`, so another site's background requests do not carry it, and antiforgery tokens are different in every response. Keep both true if either is changed.

### Public origin and `AllowedHosts`

Email links that carry a credential — password reset, magic link, invite accept, email-change confirm, signup verification — used to be built by interpolating the inbound request's `Host` header. Anyone could therefore have a genuine reset email delivered to a victim with the token pointing at their own site. Two settings close that, and a deployment should set both:

- **`PUBLIC_BASE_URL`** — the public origin those links are built from. Once set the request `Host` is ignored for link building (and for the OAuth protected-resource metadata document). Unset, the old request-derived behaviour stays for compatibility and a warning is logged at startup.
- **`AllowedHosts`** — `appsettings.json` ships `*` so a fresh checkout runs anywhere; set it per deployment (env var `AllowedHosts`, semicolon-separated) to the real host names, and Kestrel's host-filtering middleware refuses a foreign `Host` before any handler runs.

`PUBLIC_BASE_URL` is what makes the links correct; `AllowedHosts` is what stops the forged request reaching the handler at all.

## What's deliberately not here

- Horizontal scaling. Blazor Server's SignalR connections are sticky to the server; one instance is enough for this load.
- An external queue or worker process. Generation is synchronous and finishes in under a second, and it stays that way. Heavier work (build imports, discovery, deliveries, environment refreshes, off-site restores) runs off the request thread through in-process channel-backed queues inside the same container — no broker, no separate worker deployment.

Multi-tenancy, by contrast, *is* here: every editable entity is scoped to an organisation. A single-org deployment turns the multi-tenant surfaces off with `SINGLE_TENANT_MODE=1` (above), which hides them without relaxing the isolation itself.

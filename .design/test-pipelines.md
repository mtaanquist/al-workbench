# Test pipelines

Status: v14, on `staging/v14.0.0`. Test apps are built (slice 1, merged); running them is being
built. The spike this comes from, with the research and sources, is `plans/test-pipelines.md` in the
project files; this document records what was decided (#1027).

## What it is for

A Business Central consultant wants their customer's tests to run against every build, and against
the next minor and major version before the customer is moved to it, without owning a Windows build
machine of their own. A **test pipeline** points at a build pipeline and runs that build's tests in
a fresh Business Central container on a **test host**, and the results sit next to the build.

## Test apps (built, slice 1)

- **Recognised** by a dependency on one of Microsoft's test framework apps (Library Assert, Test
  Runner, Any and the rest, by id, else by name), or by sitting in a test folder; a hand-uploaded
  package also by its app id matching one a build recorded as a test app
  (`AppJsonManifestParser.IsTestApp`, `oe_project_build_test_apps`). See
  `object-explorer-project-builds.md`, section 2e.
- **Compiled only when asked.** The build pipeline setting "Compile test apps too" is off by
  default (Mads, 2026-12-22). When on, a test app that does not compile fails the build, the pull
  request check and the preview check, like any other app.
- **Never shipped.** Test apps are not delivered, released on GitHub, indexed in Object Explorer or
  offered in a download; a test app is refused on a production environment however it gets there
  (upload by hand, booked upload, on-premises upload; #1887).
- **Symbols** for the test framework come from the same Business Central artifact the build already
  downloads (#1022).
- **Creating them:** New Workspace can put one beside each extension, and an existing GitHub
  repository can get them as a pull request. Layout, dependencies and the `60000..69999` id range
  are in `generation-engine.md`, "Test apps".

## Running tests

### The runner is `al runtests`

AL-Go v10.1 moved its test running to Microsoft's headless `al runtests` command, which ships in the
compiler package AL Workbench already installs and runs on any OS. We call it directly instead of
making customer repositories AL-Go repositories. It needs a Business Central 29 server (28 may
work), takes the test codeunits to run, and returns JSON results per test method. Known limits we
accept and say in the UI: it does not run `Legacy` tests, and it passes a test that raises a message
or a page without a handler (microsoft/AL#8404).

### The test host is a gateway

A Business Central server only runs in a Windows container, so tests need a Windows machine. That
machine runs the on-premises gateway (`on-prem-gateway.md`) with a test host role: it dials out to
AL Workbench, claims `run-tests` commands, and runs them. Nothing reaches into the machine, and AL
Workbench never starts, stops or creates machines; the machine is the organisation's to run.

- **Machine:** its own (the production server is too small): an Azure Windows Server 2022 VM of
  about 8 cores and 32 GB, or a box in the office. It holds only caches, so it can be rebuilt from
  a setup script at any time.
- **One run, one fresh container.** The gateway starts the generic Business Central image for the
  run's artifact (country and version), imports the organisation's licence, publishes the test
  framework from the artifact and then the build's apps and test apps in dependency order, runs
  `al runtests`, posts results and log, and removes the container whatever happened. On start-up
  and hourly it removes any of its containers no running command owns.
- **Container credentials** are generated on the host and never leave it.

### Slots: "Test containers at once"

A site setting on `system_settings` (`test_container_concurrency`, 1 to 8, default 2), on
`/site-admin/settings/builds` beside the build limit: how many `run-tests` commands are out at once
across the site. Runs beyond it wait as queued runs, in the build queue's order: pull requests, then runs
after a build, then nightly runs. The gateway's own settings file may set a lower cap for its
machine's memory.

### Licence

An org Admin uploads the organisation's Business Central licence (typically a partner development
licence) under Administration → Business Central, "Licence for test runs". It is needed for apps numbered outside what the container's demo
licence covers.

- **Stored encrypted** with the Data Protection key ring under its own purpose string, like the SMTP
  password (decided 2026-12-22). Losing `app-keys` means uploading it again. This differs from the
  customer licences on on-premises environments (`oe_project_licenses`, plain), because a partner
  licence is Consortio's own and works for every customer.
- **Shown** as its file name, upload date, who uploaded it and its expiry date. The expiry is read
  from the file where it shows it as text (Microsoft doesn't document the `.bclicense` layout, so
  this is best effort), else the Admin types it; a new file never inherits the old date. The section
  warns 30 days ahead and once it has expired. It can be replaced or removed, never downloaded; the
  audit log records each change without the file.
- **Read** by a test run for whoever started the run, with no admin check; a licence that no longer
  decrypts reads as none, and the run says to upload it again.
- **Sent** with each `run-tests` command as a command file, hash-checked by the gateway, and gone
  with the container.

### A test pipeline

Its own pipeline kind, beside build and deployment pipelines, because a run takes minutes on another
machine, may target another version, and wants its own history and schedule.

- **Setup:** the build pipeline it follows (which must have "Compile test apps" on), the version to
  test on (the build's own, next minor, next major), and when (after every successful build, nightly,
  by hand). No host is chosen: with one site-wide container limit there is one pool of test hosts. A
  host field arrives if an organisation ever needs its own.
- **As built (slice 2):** `oe_test_pipelines`; `/pipelines/tests` (list), `/pipelines/tests/new`,
  `/pipelines/tests/{id}/edit` and `/pipelines/tests/{id}`, plus a section on the solution's
  Pipelines tab and "Tests" under Pipelines in the sidebar. New pipelines start enabled, since a test
  run changes nothing a customer sees. Archive (not delete) as with deployment pipelines: archiving
  disables and frees the name; restoring leaves it disabled. The runs table and starting runs come
  with the `run-tests` verb.
- **A run** is a row with its build, the exact Business Central build tested on, the host, counts,
  duration and log; results per test method below it.
- **Results show** on the test pipeline, on the build ("Tests: 212 passed, 3 failed"), beside build
  state on the solution and dashboard, and later as a GitHub check on pull requests.

### The run-tests command, as built

`ALWorkbench.Gateway.Core/TestRuns/`. A gateway is a test host when its `gateway.toml` has a
`[test_host]` section:

```toml
[test_host]
containers = 2          # test containers at once on this machine, 1 to 8 (default 1)
memory = "8G"           # per container (default 8G)
# image = "mcr.microsoft.com/businesscentral:ltsc2022"   # the default
# isolation = "process"                                  # or "hyperv"
# artifact_cache = 'C:\bcartifacts.cache'               # downloaded artifacts, kept between runs
```

A file with mistakes drops the section with every other permission, so test runs stop too. The
section is reported in the policy report (`testHost`), which is how AL Workbench knows the gateway
takes runs and how many at once. `run-tests` commands run beside the gateway's other commands, each
waiting for one of the host's containers; everything else stays one at a time.

The command carries the artifact URL (only Microsoft's artifact hosts, `/{type}/{version}/{country}`),
the build's apps and test apps as files, the licence file when the organisation has one, and the
version and nuget.org SHA-512 of the development tools package to run `altool` from. One run:

1. Reads each app from its file (id and version must match the command), its dependencies, and the
   test codeunits (`Subtype = Test`) from each test app's `SymbolReference.json`. No test codeunit
   fails the run.
2. Fetches the tools package from nuget.org into the gateway's state folder once per version,
   checking the hash before unpacking.
3. Starts `awb-test-<command id>` from the image with the artifact URL, a generated password, the
   licence and the shared folder, labelled `alworkbench.test-run` and with the command id. The
   password goes in an env file deleted once Docker has read it; it never leaves the machine.
4. Waits for "Ready for connections!", streaming the container's log to the run's log.
5. Inside the container, reads the server instance, version and published apps and lists the test
   framework apps in the artifact; the gateway works out which of them the test apps need, in
   dependency order, and publishes, syncs and installs those and then the build's apps.
6. Runs `altool runtests` from the host against the container's address on the development port,
   and reads its JSON results.
7. Removes the container, whatever happened. On start and hourly it removes any labelled container
   no running command owns.

The result is `GatewayRunTestsResult`: counts, the Business Central version, the step it reached,
and per method results, cut at 20,000.

### Runs, as built

`oe_test_runs` (one row per run; the row is the queue) and `oe_test_run_results`.
`TestRunService` starts and lists runs; `TestRunDispatcher` (a polled scheduler, every 30 seconds,
`DISABLE_TEST_RUNS=1` to stop it) moves them along:

- **Queued** by "Run tests now" (latest successful build with test apps; anyone who may manage the
  solution), after a build (the build pipeline's latest successful non-preview build with test apps,
  finished within a day and after the test pipeline was set up, once per build), or nightly (from
  02:00 UTC, once a day, latest successful build).
- **Sent** to one of the organisation's own test host gateways that is approved, online and has a
  container free by its own count, while fewer than "Test containers at once" are out across the
  site. People's runs go first, then after-build, then nightly, oldest first. Test hosts are per
  organisation, since a gateway belongs to one; the limit is summed over every organisation's
  visit.
- **Ended** when the command ends: passed, failed (a test failed), could not run (the container,
  publishing or the host failed, or the command expired), or cancelled (only before it is sent).
  The command's log is copied into the run.

Pages: the test pipeline lists its last 50 runs and has "Run tests now"; `/pipelines/tests/{id}/runs/{runId}`
shows a run's results, failures first, and its log. Both refresh while a run is open. Not yet:
results on the build page and the dashboard, cancelling a run already sent.

### Later

A deployment pipeline that requires passed tests; MCP tools to read runs; the customer's online
sandbox as a second kind of test host (#1025); running tests without a server.

## Phasing

1. Test apps: compile, never ship, create (done).
2. Hands-on run on the test machine to settle start times, memory and the licence import.
3. The "Test containers at once" setting, the licence upload, the test pipeline entity and pages
   (none need the machine).
4. The gateway's test host role and the `run-tests` verb (built; waiting for the first run on a real test machine).
5. Pull request checks, preview-check integration, deploy gate, MCP.

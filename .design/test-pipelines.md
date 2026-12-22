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

### Later

A deployment pipeline that requires passed tests; MCP tools to read runs; the customer's online
sandbox as a second kind of test host (#1025); running tests without a server.

## Phasing

1. Test apps: compile, never ship, create (done).
2. Hands-on run on the test machine to settle start times, memory and the licence import.
3. The "Test containers at once" setting, the licence upload, the test pipeline entity and pages
   (none need the machine).
4. The gateway's test host role and the `run-tests` verb.
5. Pull request checks, preview-check integration, deploy gate, MCP.

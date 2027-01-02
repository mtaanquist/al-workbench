# GitHub integration, phase 2

Milestone "GitHub integration, phase 2" (issues #626-#633). Builds on the App, the
per-organisation connection, the per-user link and the shared repository picker that
`github-integration.md` describes; read that document first, because every rule in it
still holds here - the credential split, the single resolver
(`GitHubRepositoryService.ResolveAsync`), "404 is never gone", "an answer we could not
get is a refusal", the field-keyed `PlanValidationException` refusals.

This document is the spec for the eight issues. Where it disagrees with an issue body,
this document wins and the deviation is called out. Each section carries a **Decisions**
list settled before the code was written and an **As built** list appended by the
implementer.

## What phase 2 changes about the phase 1 fences

Phase 1 kept two fences that phase 2 relaxes deliberately, both inside the sanctioned
shapes `CLAUDE.md` already names:

- **"No queue - every GitHub call runs on the request thread."** Three features here
  are background work by nature: repository discovery (#629), translation-memory ingest
  (#631) and the pull-request compile gate (#627). They run on the existing in-process
  bases (`PolledScheduler`, `JobQueue`/`QueueDrainWorker`) - no broker, no external
  queue. Everything a *person* triggers still runs on the request thread behind a
  loading state.
- **"Webhooks are out of scope - nothing needs GitHub to call us."** #627 is the first
  inbound call. It is one anonymous `POST`, verified by HMAC over a deployment-wide
  secret, that only ever enqueues.

Two things phase 2 does **not** do without the maintainer's explicit yes, and the
implementations are written so they do not need to:

- **No new `IgnoreQueryFilters()` call site.** Every scheduler enumerates
  `organizations` (a table with no tenant filter) and enters an `AmbientOrganizationScope`
  per org before reading that org's settings, the way `EnvironmentRefreshScheduler`
  does. The webhook worker resolves an `installation_id` back to an organisation the
  same way. A single cross-org lookup would be cheaper; it is a fence crossing and is
  listed as an ask, not done.
- **One new key-ring-encrypted secret**, the webhook secret (#627), on
  `system_settings`, redacted by `AuditInterceptor` like the App's private key. The issue
  asked for exactly this; the PR body says so.

## Shared plumbing

- **`GitHubAppClient` is `partial`.** Each feature adds its REST calls in its own file
  (`GitHubAppClient.Releases.cs`, `GitHubAppClient.Checks.cs`, `GitHubAppClient.Rulesets.cs`,
  `GitHubAppClient.Blobs.cs`) so parallel work does not fight over one 1,200-line file.
  Same conventions: credential first, `JsonDocument` reads, anonymous-object writes,
  `GitHubApiException` on refusal, a `CancellationToken` on every method.
- **`app.json` parsing moves out of `ProjectBuildService`.** `ParseManifest`,
  `AppJsonManifest`, `AppJsonDependency` and the test-folder exclusion rules become a
  static `AppJsonManifestParser` (`Services/ObjectExplorer/Import/AppJsonManifestParser.cs`);
  the build service delegates. #629 lifts it; #630 extends `AppJsonDependency` with the
  dependency `version` the current parser drops.
- **Translation-file rules move out of `GitHubTranslationService`.** "A `.xlf` whose
  parent folder is `Translations`, at any depth" and the language/source detection
  become a static `TranslationFileRules`; the Translator page and the ingest (#631) both
  use it.
- **Which GitHub permissions the App needs grows.** Phase 1 needed `administration`,
  `contents`, `metadata`, `pull_requests`, `members`. Phase 2 adds `checks: write`
  (#627) and uses `contents: write` for Releases (#632) and `administration: write` for
  rulesets (#628). `GitHubPermissionLabels` describes the new ones; the SiteAdmin
  walkthrough names them.

## #629 Discover AL repositories across the connected organisation

Named user: a BC consultant who has just connected their GitHub organisation and wants
to see which of its repositories the workbench does not know about yet.

**Decisions**

- The existing "project discovery" (`ProjectDiscoveryQueue`, `oe_projects.discovered_*`)
  is *extension* discovery inside one solution and keeps its name. This feature is
  **repository discovery**: `RepositoryDiscoveryService`, `RepositoryDiscoveryScheduler`,
  table `github_repository_candidates`.
- A candidate row is per org: `full_name`, `html_url`, `clone_url`, `default_branch`,
  `app_name`, `app_id`, `app_json_path`, `discovered_at`, `last_seen_at`, `ignored_at`,
  `ignored_by_user_id`. A repository that stops matching (app.json removed, repository
  gone) is removed on the next sweep; an ignored one stays ignored until it is tracked.
- **The probe is one recursive tree read per repository** (`ListTreeAsync` at the
  default branch), looking for `app.json` at the root or exactly one folder down,
  skipping test folders by the same rules the build uses. The manifest is then read
  once for its name and id. No clone.
- **The sweep runs daily** (`RepositoryDiscoveryScheduler : PolledScheduler`, fixed hour,
  `DISABLE_GITHUB_REPOSITORY_DISCOVERY_SCHEDULER=1` opt-out) and **on demand** from the
  Solutions page ("Check GitHub now"), on the request thread behind a loading state.
  Both use the installation token: listing the organisation's repositories is an act of
  the organisation.
- **The panel narrows to the viewer.** "N AL repositories in {org} are not tracked yet"
  is computed *after* `GitHubAccessService.FilterAccessibleAsync` for the person
  looking, so a repository they cannot open is neither counted nor listed. Narrowing is
  per user by construction, so it happens at render time in the panel's own service
  scope, not in the sweep.
- **"Already tracked" is decided against every solution in the org**, not just the ones
  the viewer can see - otherwise a repository a Private solution already tracks would be
  offered as untracked and leak that solution's existence. The subtraction runs over
  `oe_project_repositories` under the ordinary tenant filter, matched on the normalised
  clone URL; the display list is what the GitHub check narrows.
- **Track as solution** is a compact inline form, not a bare click: the solution name
  (from `app.json`) and the artifact country (from the organisation's auto-import
  country when set) are pre-filled, and the person confirms. `ProjectService.CreateProjectAsync`
  requires a country, so a silent default would be a guess made for them. **Ignore**
  stamps `ignored_at` and the row disappears from the panel.
- The panel is an interactive child component above the list on `/solutions`
  (`ProjectsBrowser` stays static SSR). It renders nothing at all unless the
  organisation allows GitHub repositories, has connected one, and the viewer has linked
  their account - the same rule as #624's picker.
- No MCP tool: discovery proposes and a person decides; agents list repositories through
  #633's `list_repositories`.

**As built**

- **The table is `github_repository_candidates`**, with the columns the decisions
  name, a unique `(organization_id, full_name)` the sweep upserts on, and the
  ordinary tenant query filter. Migration `20260918000000_AddGitHubRepositoryCandidates`.
  No `IgnoreQueryFilters()` call was added anywhere on this feature's path.
- **`AppJsonManifestParser` is the lift the shared-plumbing section called for.**
  `AppJsonManifest`, `AppJsonDependency`, `ParseManifest` and the test-folder rules
  moved there unchanged; `ProjectBuildService` keeps `IsTestSegment` and
  `ParseManifest` as one-line forwarders so the build's own call sites and tests
  did not move. The excluded-folder list (`.alpackages`, `.git`, ...) went with
  them, because the probe needs exactly the same answer the walk does.
- **The probe reads the tree once and at most one manifest.** Root first, then
  one-folder-down paths in a stable order, so two sweeps over an unchanged
  repository settle on the same manifest; the first path that parses wins and the
  rest are not fetched. A tree GitHub cropped is used as far as it goes, with a
  warning - the alternative is a call per folder, which is what the recursive read
  exists to avoid. A repository whose probe throws is logged and skipped: one
  unreadable repository must not cost the organisation its sweep.
- **A vanished candidate is deleted even when it was ignored.** The finding is
  what the row records, so when the repository stops matching there is nothing
  left for the decision to apply to. An ignored row whose repository is still
  found keeps its `ignored_at`, and tracking one deletes the row outright.
- **"Already tracked" ignores solutions in the recycle bin.** The subtraction is
  over `oe_project_repositories` joined to non-deleted solutions, matched on the
  clone URL with the `.git` suffix and trailing slash stripped - the same
  normalisation `ProjectDetail` uses when it refuses a duplicate pick.
- **The panel loads its list after its first render, not during it.** Narrowing
  costs one call to GitHub per candidate, so "Checking GitHub..." is only honest
  if it is on screen while that happens; readiness itself is two cached database
  reads, so an unreachable GitHub cannot hold up the Solutions page behind it.
  Every read runs in the component's own service scope, as `RepositoryPicker`
  does.
- **The panel renders nothing until it can help**, and that includes while it is
  still working out whether it can: the organisation must allow GitHub, have
  connected one, and the viewer must be linked. Failing that, the Solutions page
  is exactly what it was.
- **`RepositoryDiscoveryScheduler` sweeps at 04:00 UTC**, an hour after the
  environment refresh so the two do not share a peak, polling every five minutes
  on `PolledScheduler` with `DISABLE_GITHUB_REPOSITORY_DISCOVERY_SCHEDULER=1` as
  the opt-out. It enumerates `organizations` and enters an
  `AmbientOrganizationScope` per organisation, exactly as
  `EnvironmentRefreshScheduler` does; an organisation that fails is logged and the
  sweep carries on.
- **No MCP tool**, as decided.

## #628 Repository standards when the workbench creates a repository

Named user: an org Admin who wants every repository the workbench creates to look like the
ones their team already maintains by hand.

**Decisions**

- **Per-organisation, two parts.** A **branch ruleset** for the default branch, stored as
  one JSON column `organization_settings.github_repository_ruleset_json`
  (`GitHubRepositoryRuleset`: require a pull request, required approvals, require linear
  history, required status checks, block force pushes), and a **set of files** added to
  every new repository, stored in a new table `github_repository_standard_files`
  (`path`, `content`, `ordering`, `updated_at`; unique `(organization_id, path)`). The
  files are plain text, not mustache: they are the same in every repository by
  definition.
- **Not `organization_files`.** That table's rows are template opt-ins the generator
  emits; standards are applied to a repository regardless of template and never appear
  in a ZIP. A third `OrganizationFileScope` would have muddled the "Always-included
  files" page for both audiences.
- **Applied in the same commit as the workspace**, on the installation token, then the
  ruleset via `POST /repos/{owner}/{repo}/rulesets`. They arrived as a second commit of
  their own until issue #811 folded them into the workspace commit, whose tree is built
  from nothing and so has to describe the whole repository; the ordering that matters
  (files before ruleset) is unchanged. A standards file at a path the generator
  also produced replaces it - the organisation's standard wins over the template.
- **A ruleset refusal is a warning, not a failure.** By then the repository exists and is
  committed, so the success card says so and names what GitHub refused (typically the
  missing `administration: write` grant), rather than leaving a repository behind with
  a stack trace over it. Files are committed before the ruleset is attempted, so a
  ruleset that requires a pull request never blocks the standards commit.
- **Admin surface:** a "Repository standards" row on Administration -> Repositories,
  in the connected block after "What the workbench may do there", linking to a dedicated
  editor page (`/admin/administration/repositories/standards`) modelled on
  `AdminTemplateFiles`. The row summarises what is configured ("3 files and a branch
  ruleset").
- **New Workspace shows one line**, not options: "Will be created with your
  organisation's repository standards" in the create-repository card's caption, only
  when anything is configured. The MCP `generate_workspace` result gains the same fact.
- Retro-fitting existing repositories stays out of scope, as the issue says.

**As built**

`GitHubWorkspaceRepositoryService.CreateAsync` reads
`GitHubRepositoryStandardsService.GetAsync` once, before it writes anything, and hands the
files to the fill and the ruleset to the step after it - so an organisation that never
opens the page pays one query and no extra call to GitHub. The result record grew
`StandardsFileCount` and `StandardsWarning`, and the MCP `RepositoryCreationResult` grew
the same two, both defaulted so no existing caller had to change.

Standards are laid over the generated files by path before anything is uploaded, so an
override is one blob and one tree entry rather than a second commit replacing a file the
first one just wrote. The one-file shortcut this used to have to dodge is gone with the
second commit; a workspace of a single file would take the same route as any other.

A ruleset is only posted when it asks GitHub for something. `GitHubRepositoryRuleset.IsEmpty`
is the guard, and it is why "3 approvals" with "require a pull request" switched off counts
as nothing configured everywhere: the summary sentence, the New Workspace caption and the
call itself. A ruleset named after the workbench that enforces nothing would be worse than
no ruleset.

`GitHubApiException` from the ruleset call is caught, logged at Warning and returned as a
sentence; everything else on the path still throws. The failure that matters in practice is
the missing `administration: write` grant, and the sentence says what to ask for without
naming the permission, the way the create-repository refusal already does.

`CreateRepositoryRulesetAsync` lives in `GitHubAppClient.Rulesets.cs` and sends the full
`pull_request` parameter object (the four booleans as well as the approval count) and
`strict_required_status_checks_policy` alongside the check contexts, because GitHub rejects
a partial parameter object on those two rules. The ruleset carries a fixed name,
`AL Workbench repository standards`, so somebody reading a repository's settings can see
which rules were not written by hand. **These request shapes are from the documented API and
have not been exercised against api.github.com from this environment** - the same caveat
phase 1's tests carry.

Storage split the way the decisions above set out: the ruleset as one nullable jsonb column
with a value converter (null means "not configured", which stays distinguishable from an
empty one), the files as `github_repository_standard_files` under the ordinary tenant query
filter. No `IgnoreQueryFilters()` call was added; every read names the acting organisation
id. Saving the ruleset invalidates `OrganizationConfigService`'s settings cache, since the
column now rides on the row that cache holds.

`github_repository_standard_files` is listed in `TenantTableCatalog.ContentTables`, which is
what makes it part of a per-tenant backup and of an organisation's prorated disk usage.
`TenantTableCatalogTests` catches a new tenanted table that is not - a standards file that
survived a per-tenant restore only by accident would be a quiet data-loss bug.

The editor page is Admin-only and its Save is an outline button: the page has no primary
action, because Generate owns that everywhere in this app. Path validation is the same rule
the always-included files use, which already admits `.github/workflows/build.yml` and
`CODEOWNERS`. The list is reconciled by primary key, so renaming a file keeps its row rather
than deleting and re-adding it.

New Workspace says one line and offers no choice, as decided. It is rendered from the same
summary the Repositories row uses, read in `OnInitializedAsync` alongside the GitHub
readiness - one more database read, no call to GitHub, so the card still renders while
GitHub is down. The success card names the second commit and shows the ruleset warning as a
warning beside the success rather than instead of it.

### Default standards: keeping test up to date with main

New repositories get a `test` branch beside the default branch, and keeping it current by
hand is the chore teams kept skipping. The fix lives in the customer's repository, not in
the workbench: a GitHub Actions workflow, `.github/workflows/refresh-test.yml`, seeded as a
**default repository standard**. The workbench only puts it there; it never runs, watches or
re-applies it.

- **A row, not code.** It is an ordinary `github_repository_standard_files` row, so an Admin
  edits or deletes it on the Repository standards page like any file they added. New
  organisations get it when they are created (signup, and the system org on a fresh
  database); existing ones got it from the `SeedRefreshTestWorkflow` migration, which keeps
  an Admin's own file at the same path. It is never re-seeded on boot, so a delete sticks.
  The body is `DefaultRepositoryStandardFiles.RefreshTestWorkflowContent`.
- **Merge, never reset.** On every push to `main` (and on demand) the workflow merges `main`
  into `test` through the merges API. A force-reset would be simpler and would throw away
  work that is on `test` but not yet on `main`, which is what `test` is for.
- **When it cannot merge, it opens a pull request instead of failing quietly.** A conflict,
  branch rules on `test`, or a change to a workflow file (the built-in token may not push
  those) all end in a pull request into `test`. It comes from a branch of its own,
  `refresh-test-from-main`, so resolving a conflict in the browser commits there rather than
  to `main`. An open pull request is fast-forwarded, never reset, so a half-finished
  resolution survives the next push to `main`.
- **Needs one repository setting** for that pull request: "Allow GitHub Actions to create
  and approve pull requests". Without it the run fails with a message saying so, so
  somebody gets the failure email. Any other refusal it does not expect (a 5xx, an
  unreadable `test`) also fails the run rather than reporting success.
- **Merge the pull request with a merge commit.** A squash leaves `main`'s commits out of
  `test`'s history and the next run meets the same conflicts. The workflow's header and the
  pull request body both say so. Pull requests opened by the built-in token start no other
  workflows, so required Actions checks on `test` need a push or a reopen; the header says
  that too.
- Merges pushed by the built-in token do not start other workflows, but the workbench's own
  build pipelines listen to the GitHub App's push webhook, so the `test` pipeline still
  builds the result.

Every repository the workbench creates also has **"Automatically delete head branches"**
turned on (`delete_branch_on_merge` on the create call). GitHub has no organisation-wide
default for it.

## #626 Cookbook: apply a recipe to a repository, and update every repository that took it

Named user: a consultant on a customer project who found the right recipe and wants it
in the customer's repository as a reviewable change, not a ZIP on their desktop.

**Decisions**

- **One operation, two callers.** `GitHubRecipeDeliveryService.ApplyAsync(recipeId,
  repoFullName, customerName?)` commits the recipe's files at their `RelativePath` onto
  `aldt/recipe-<id>-<slug>` **with the user's token** and opens a pull request into the default
  branch. The download modal calls it once; the admin "Open update pull requests" calls
  it once per repository that took the recipe. The pull request body says which it is.
- **Branch reuse, then stepping.** If `aldt/recipe-<id>-<slug>` has an open pull request, the
  commit is added to it (find-before-create, as the Translator does). If the branch
  exists with no open pull request (merged or closed), the name is stepped (`-2`, `-3`)
  as extension delivery does, so history is never rewritten.
- **Files are written over, never merged.** A repository that has since diverged in the
  recipe's files gets the pull request anyway; the diff shows the conflict. No three-way
  merge (the issue says so).
- **Attribution is a place.** `recipe_downloads` gains `repository` (the full name) and
  the `Source` enum gains `Repository`; `project_id` is still resolved from the customer
  name when one is given. "Where this recipe has been used" on the admin page shows the
  repository, and the distinct repositories are what "Open update pull requests" iterates.
- **The update button appears only when it can act**: the recipe has been applied to at
  least one repository and the Admin looking has a working GitHub link. It opens one
  pull request per repository, as the Admin, and reports per repository - one refusal
  does not stop the others.
- **`apply_recipe`** is the MCP twin, in `CookbookTools`, taking a recipe id, a
  repository as `owner/name` and an optional customer name, returning the pull request
  (`RepositoryDeliveryResult`). It routes through the same service, so the resolver gate
  is inherited. `.design/cookbook.md`'s "downloads are a web-UI flow only" sentence is
  corrected.

**As built**

- `GitHubRecipeDeliveryService.ApplyAsync(recipeId, repoFullName, customerName?)`
  returns `GitHubRecipeDelivery(Repository, PullRequest, IsNewPullRequest, FileCount)`.
  It needed no new REST call: every primitive the commit uses - branch head, commit
  tree, blob, tree, commit, create/update ref, find/create pull request - was already
  on `GitHubAppClient` from phase 1, so this feature adds no
  `GitHubAppClient.<Feature>.cs` file and leaves that class as it found it.
- **Branch choice is one read-only walk, not two rules.** `aldt/recipe-<id>-<slug>`,
  `-2`, `-3`... are tried in order and each is asked two questions: is a pull request
  open on it (join that one, and commit on the branch's own head), and does the branch
  exist at all (if not, cut it from the default branch head). The first name to answer
  either is the target. That is a superset of the spec's "reuse the base name, else
  step it", and it covers the case the literal reading gets wrong: once the base
  name's pull request is merged, a third apply would open a *third* pull request
  beside the still-open `-2` rather than joining it. Ten names is the cap, as
  extension delivery uses.
- **The recipe id is in the branch name (#1600).** Names were `aldt/recipe-<slug>` at
  first, so two recipes whose titles slug the same shared one branch, and the second
  apply joined the first recipe's pull request. The id keeps them apart. A recipe's pull
  request opened under the old name is still joined until it is merged or closed: before
  the walk starts a new branch, it asks the old names (`aldt/recipe-<slug>`, `-2`...) for
  an open pull request, stopping at the first name with no branch. Because the old name
  is shared by every recipe with that slug, one found there is joined only when its title
  is this recipe's ("Apply the <title> recipe") and this recipe has been applied to that
  repository before; otherwise a new-style branch is started. An old name for a title
  that starts with a number can equal a new one (recipe 7 "12 Setup" was
  `aldt/recipe-12-setup`, recipe 12 "Setup" is now), so the new-style walk steps past an
  open pull request whose "Apply the X recipe" title slugs to exactly the branch it is
  on. Any other open pull request on a new-style name is joined, retitled or not: the id
  says whose it is.
- **The tree's base is the target's own tree**, not always the default branch's -
  otherwise the second commit on a reused branch would silently revert the first.
  Files are still written over rather than merged, as the issue asks.
- **"Which it is" is on the commit message, not the pull-request body.** A body is
  only ever written when the pull request is opened, so by the time a second commit
  joins one the words are already there and could not be corrected; the body says
  what the pull request brings, and the commit says "Apply" or "Update".
- **The attribution row is written after the pull request exists.** A row for a
  commit that never landed would send the next round of fixes to a repository that
  never took the recipe, which is exactly the question the row is kept to answer.
- `recipe_downloads.repository` (text, 300, nullable) and `RecipeUseSource.Repository`,
  in migration `20260920000000_AddRecipeDownloadRepository`. No new index: the admin
  card reads one recipe's rows, which the existing
  `(organization_id, recipe_id, downloaded_at)` index already serves.
- **The zip-slip-safe path join and the title slug moved to
  `Services/Cookbook/RecipePaths.cs`.** A recipe now leaves the app two ways and both
  have to produce the same paths; `CookbookEndpoints.BuildSafeEntryPath` stays as a
  one-line delegate so the existing tests still name the rule where they found it.
- **The download modal gains an "or" section, not a second dialog.** It renders only
  when `GetAccessAsync` says Ready - somebody with no GitHub account connected is not
  told about a door they cannot open - and its button is an outline one, so the
  download stays the dialog's only primary action. The customer name above is shared
  by both paths. On success the dialog closes and the page carries the pull-request
  link, because that link is what the consultant sends on.
- **The admin card iterates in the page, not in a service.** "Open all" awaits one
  apply per repository in order and records each outcome against its row; a refusal is
  caught per repository so one archived repository does not stop the rest. No queue -
  this is a person pressing a button behind a loading state, like every other GitHub
  call a person triggers.
- `apply_recipe` returns the shared `RepositoryDeliveryResult`, which gained an
  `IsNewPullRequest` defaulting to true (a `generate_*` tool always opens a fresh pull
  request, so the default is right there and the DTO stays one shape).
- Tests: `GitHubRecipeDeliveryTests` (13), `ApplyRecipeToolTests` (5),
  `RecipeDownloadTests` (+8 for the column and the distinct list), and two bUnit files
  - `RecipeDetailRepositoryTests` and `AdminRecipeUpdateRepositoriesTests` - which are
  this feature's rendered evidence, there being no browser in the build environment.

## #632 Publish build artifacts as GitHub Releases, and deliver from them

Named user: a consultant whose customer wants every shipped `.app` on the repository's
Releases page, and who sometimes has to redeploy a version the workbench did not build.

**Decisions**

- **Publish is a build-pipeline option that names a repository.** `oe_pipelines` gains
  `github_release_repository_id` (nullable FK to `oe_project_repositories`); non-null
  means "publish every successful build there". The editor offers the solution's GitHub
  repositories inside the connected organisation, so a solution with several
  repositories says which one gets the Release.
- **The tag is `v<version>`** where the version is the built app's version. A build with
  several artifacts at different versions is tagged `build-<number>` instead (it used to be
  recorded as "not published: the apps have different versions"): once builds add their
  number to each app's version, apps that keep their own Major.Minor share only the build
  number (`.design/object-explorer-project-builds.md`, "Build numbers in app versions"). A publish failure of any kind is a build log section and a note
  on the build page, never a failed build: the `.app` exists and downloads regardless.
- **Idempotent on re-run.** An existing Release at the tag has its assets replaced
  (delete then upload) and its body updated; the tag is never moved. Installation token
  throughout - a Release is an act of the organisation, and there may be no user (a
  webhook build).
- **The person is checked where there is one.** The installation token can reach every
  repository in the organisation, so it never stands in for the acting user's own rights.
  Every publish needs the person the build ran as (its recorded starter; for a build on
  push, the person those builds run as) to have write access to the repository on GitHub,
  asked with their own token for a build a person started, and asked of GitHub by the
  installation for a build on push (#1990, so a lapsed sign-in does not hold a release
  back); a build with nobody recorded is not published. Choosing (or
  changing) a build pipeline's release repository asks the same of the person saving it,
  so they hear about it at once. Listing and staging a repository's Releases need the
  acting person to be able to see it on GitHub on every call, in the UI and through
  `list_github_releases` / `stage_github_release` alike. No connected GitHub account counts
  as no access; a rate limit, server error or timeout is reported as "GitHub couldn't be
  reached, try again", never as a refusal. A renamed repository's redirect is followed.
- **Deliver from a Release is a release-pipeline source.** `oe_release_pipelines` gains
  `artifact_source` (`build` | `github_release`) and `github_release_repository_id`;
  `build_pipeline_id` becomes nullable and is required exactly when the source is
  `build`. Choosing a tag downloads the `.app` assets and **stages them as a
  `OeProjectBuild` row** (status `ready`, no pipeline, `github_release_tag` set) with
  `OeProjectBuildArtifact` rows, so `DeliveryService` and every downstream reader work
  unchanged. `ScheduleDeliveryAsync` accepts a staged build for a Release-sourced
  pipeline in place of the build-pipeline check.
- **Asset downloads follow the redirect by hand.** The typed client does not follow
  redirects (a 302 is an answer elsewhere), so the asset call reads `Location` and fetches
  the storage URL without the Authorization header.
- **Refusals are plain.** A "restrict tag creation" rule surfaces as GitHub's own message
  on the build; a Release whose assets are not `.app` files is refused at staging time.
- **MCP:** `BuildRow` gains `GitHubReleaseTag`/`GitHubReleaseUrl`; a new
  `stage_github_release(releasePipelineId, tag)` returns the staged build so
  `publish_build` can take it; `list_github_releases(releasePipelineId)` lists the tags.
  `.design/saas-delivery.md`'s "the artifact source is this build pipeline's builds" is
  widened accordingly.

**As built**

- **Publishing hangs off the build worker, not off the build service.**
  `ReleaseImportWorker` calls `GitHubReleaseService.PublishBuildAsync` immediately after
  `MarkBuildReadyAsync`, inside the same DI scope and ambient organisation identity. That
  is the one point where a build is final *and* nothing downstream is waiting, so a
  publish can only add to it. The call is wrapped twice - the service catches GitHub's
  refusals itself, the worker catches everything else - because "a publish failure is
  never a build failure" has to hold for a bug in the publisher too.
- **The outcome lives in three places, and each is for a different reader.**
  `oe_project_builds.github_release_tag` / `_url` / `_error` are what the build card
  renders ("Published as v1.2.3.0", linked, or "Not published to GitHub: ..."); a
  `oe_project_build_logs` row headed "GitHub Release" is what the raw log download shows;
  the returned `GitHubReleasePublishResult` is what a caller acts on. The log row is
  appended after `PersistLogsAsync` has run rather than fed through it, so publishing does
  not have to be part of the build service's log lifecycle.
- **The tag doubles as the staged-build marker, and `pipeline_id is null` is the other
  half of it.** A build with a tag and a pipeline was compiled here and published there; a
  build with a tag and no pipeline was downloaded from a Release. `ScheduleDeliveryAsync`
  distinguishes them on exactly that pair, so nothing new had to be added to say which
  kind of build a delivery is publishing.
- **Staging is idempotent on `(tag, release URL)`, not on the tag alone.** Two release
  pipelines in one solution can draw from different repositories, and both their `v1.0.0.0`
  releases are real; matching the URL as well keeps "which one did we deploy" a question
  with one answer without inventing a repository column on the build.
- **The `.app`'s manifest is read directly, not through `AppPackageReader`.** Staging wants
  a name and a version; the full reader parses every symbol in the package, which on a
  base-app-sized `.app` is minutes of work for two strings. `GitHubReleaseService` opens the
  zip behind the 40-byte NAVX header, reads `NavxManifest.xml`, and falls back to the
  `Publisher_Name_Version.app` file-name convention and then to the bare file name. No new
  package.
- **The publish path never asks `GitHubRepositoryService.ResolveAsync`.** That resolver is
  the *user*-credential gate, and a build worker has no user - a webhook build will have
  none at all. The repository is instead pinned to the pipeline's own
  `oe_project_repositories` row (which only a manager of that solution can set), checked to
  be on GitHub, and checked to sit inside the connected organisation's login before any
  call is made. The two agent-facing calls, which do run as a person, go through
  `ProjectAccess.EnsureCanManageAsync` on the owning solution.
- **The editors show nothing they cannot act on.** Both the publish select and the
  release-pipeline source choice are rendered only when
  `GitHubReleaseService.ListRepositoryOptionsAsync` returns something, which needs a
  connected GitHub organisation *and* a repository of this solution inside it. An
  organisation on Azure DevOps sees the two dialogs exactly as they were - the same rule
  #624 settled for the picker. A release pipeline with no build pipeline is no longer a
  dead end either: it now offers the GitHub source instead of only pointing at the
  Pipelines tab.
- **`build_pipeline_id` became nullable rather than gaining a sentinel**, and
  `ReleasePipelineService.ValidateAsync` writes exactly one of the two source columns -
  switching an existing pipeline to Releases clears the build pipeline it used to draw
  from. `artifact_source` is backfilled to `build` by the migration, so every pipeline that
  existed before this reads as what it already was.
- **Asset uploads and downloads are the two calls that leave `api.github.com`.** The upload
  goes to the `upload_url` GitHub hands back (on `uploads.github.com`, with the
  `{?name,label}` template stripped and the name passed as a query parameter, body as raw
  bytes); the download follows the 302 to `objects.githubusercontent.com` by hand and
  fetches it **with no Authorization header**, since the storage URL is already signed and
  handing it our installation token would be giving a credential to a service that never
  asked. A test asserts that call carries no credential.
- **`contents: write` is what a Release needs**, and `GitHubPermissionLabels` now says so in
  words ("Read and write files, and publish releases, in repositories") rather than adding a
  permission name to the tab.
- Deliberately left out: publishing a build to several repositories, a per-pipeline tag
  template (the tag is `v<version>`), draft or pre-release Releases, and any retro-fitting
  of Releases for builds that finished before this shipped.

**Review fixes.** Three things the first cut got wrong, all about the upload half:

- **The upload host is checked before the credential is attached.** `upload_url` arrives
  inside GitHub's own answer, and an empty one used to strip to a relative address that
  resolved against `api.github.com` - so a build, with the organisation's installation
  token, went somewhere nobody chose. The client now refuses anything that is not an
  absolute `https` address on a `*.github.com` host, and `GitHubReleaseService` says so in
  words when a created Release comes back without one rather than reporting a publish with
  no files as a success.
- **A file transfer is not a metadata read.** The typed client's 30-second `Timeout`
  applied to a Release asset as well, which is a few megabytes on a slow link. The client
  now has no timeout of its own; every call carries a linked deadline instead - 30 seconds
  by default, ten minutes for the upload and the download.
- **Saving a solution no longer unsets the Release repository.** `oe_pipelines` and
  `oe_release_pipelines` point at an `oe_project_repositories` row with `ON DELETE SET
  NULL`, and `ProjectService.UpdateProjectAsync` used to drop every repository row and
  re-add it - so renaming a solution silently left every Release-sourced pipeline in it
  with `artifact_source = github_release` and no repository. Repositories are reconciled in
  place now, matched on provider plus normalised URL, and only a repository the user
  actually removed is deleted. That case still nulls the pipelines, which is what was
  asked for, and `GitHubReleaseService` words the resulting state honestly ("This release
  pipeline no longer names a repository; pick one on the release pipeline.") rather than
  claiming the pipeline draws from a build pipeline.
- **GitHub rewrites some asset filenames** (spaces become dots, for one). The workbench
  reads the assets back by the name GitHub reports, not by the name it sent, so this costs
  nothing today - but a future feature that matches on the uploaded name has to read the
  name back rather than assume it.

## #627 Compile a pull-request branch and post the result as a check run

Named user: a team with no CI of its own that wants "does this still compile?" answered
on every pull request, inline in the Files tab.

**Decisions**

- **One deployment-wide webhook secret** on `system_settings`
  (`github_webhook_secret_encrypted`), entered on `/site-admin/settings/github` beside
  the client secret, with the **Webhook URL** shown read-only from `PublicOrigin` (falling
  back to the request host when unset) so the operator copies one address. Redacted in
  audit; blank keeps, a clear flag wipes.
- **`POST /github/webhook`** is anonymous, antiforgery-disabled, rate-limited, size-capped
  (1 MB; 25 MB, GitHub's own ceiling, for a `push` with a well-formed signature header,
  whose commit file lists can be large - #1126; at most four bodies that declare more than
  a megabyte, or no length, are read at once, since the body must be read before a forgery
  can be told apart. A push declaring a megabyte or less never waits for those slots; one
  source address holds at most one slot (the address the rate limiter uses); one that
  cannot get a slot within two seconds is answered 503, a slotted read that has not
  finished within ten seconds, or that the server drops for its minimum data rate, is
  answered 408, and the read buffer grows with the bytes
  that arrive rather than from the declared length - #1174), verifies `X-Hub-Signature-256` with a constant-time compare over the raw body,
  and writes a body on every response so the status-pages middleware does not rewrite a
  401 into a 400. It is on the maintenance-mode allow-list: accepting a delivery is
  enqueueing, and GitHub disables hooks that keep failing. `ping` answers 200.
- **Only GitHub's webhook addresses may deliver (#1201).** The slots above bound what
  one address can hold, but someone with many addresses could still hold them all with
  forged slow pushes. So the first thing the endpoint does, before it reads the body or
  takes a slot, is check the sender against the `hooks` ranges of `GET /meta`, and answer
  anything else 403 with a short text. `GitHubHookAddressRefreshScheduler` reads that list
  (unauthenticated, through the App's API client) about twenty seconds after start-up and
  then daily, into the singleton `GitHubHookAddressAllowList`; a failed or empty refresh
  keeps the list in use. Until a list has loaded once the check **fails open** - every
  sender is let through, with a rate-limited warning - so a GitHub outage or a host with
  no outbound route does not lose deliveries; `DISABLE_GITHUB_HOOK_ADDRESS_REFRESH=1`
  keeps it that way for good. An IPv4 sender reported as IPv4-mapped IPv6 is matched as
  IPv4; a request with no address at all is refused once a list is loaded. Redeliveries
  the recovery sweep asks for come from the same ranges, so they pass, and the sweep
  treats a logged 403 as worth resending: only GitHub's own deliveries are in that log,
  so a 403 there was a genuine delivery refused for a proxy setting or a stale list.
  **The check depends on the trusted-proxy setting.** The sender is
  `HttpContext.Connection.RemoteIpAddress` after `UseForwardedHeaders`, which takes the
  `X-Forwarded-For` value only from a peer listed in `TRUSTED_PROXIES` (or loopback),
  and only the last hop (`ForwardLimit` 1). Behind a proxy that is not listed, every
  delivery looks like it came from the proxy and is refused; the refusal warning (at most
  one every five minutes, with a count of the ones it skipped) names the address and
  points at `TRUSTED_PROXIES`, and the site admin's GitHub settings page shows when the
  list was last read and the last refused sender, for a day after the refusal. A client's
  own `X-Forwarded-For` is ignored when it connects directly from an untrusted address,
  and a trusted proxy appends the peer it saw last - **provided the only peers inside the
  trusted range are proxies.** A trusted range as wide as the compose bridge network
  (`172.16.0.0/12`) also covers Docker's port forwarding, so while the app's own port is
  published a client can connect to it, appear to come from the bridge gateway, and name
  a GitHub address; the README and `compose.yaml` therefore say to remove that mapping
  or bind it to `127.0.0.1` when Caddy is in front. The signature check still applies to
  such a request. A refusal also asks the refresh scheduler for an early read of the
  list (at most one an hour), so a range GitHub has just added is picked up while the
  recovery sweep still has resends left.
  `pull_request` with action `opened`, `synchronize` or `reopened` enqueues; everything
  else is 204. Since #963 it also takes `push`, and a `pull_request` `closed` with
  `merged: true`: both are parsed, enqueued and answered 202 behind exactly the same
  secret, size and signature checks, and neither builds anything (see **Branch
  watching** below). A tag push is 204. A pull request closed without merging is
  enqueued too (#1942), and only followed up: see **Workspace files** below.
- **The org is resolved from `installation.id` inside the worker**, by the per-org
  ambient loop (no `IgnoreQueryFilters()`). The repository is matched to
  `oe_project_repositories` rows by normalised clone URL under that org's filter; every
  solution that tracks it gets a build and a check run named "AL Workbench / Build"
  (#1940): fixed, so one organisation ruleset can require it on every repository. A
  repository still shared by two solutions from before #1200 gives the oldest solution
  that name and the others "AL Workbench / Build ({solution})"; if the oldest is deleted,
  the next one takes the name.
- **The clone uses the installation token** (`x-access-token:<token>` in the same
  `http.extraHeader` shape as a PAT). A webhook has no user, and the check runs as the
  App - the honest model the issue names. Manual builds keep the user's PAT; nothing
  about them changes.
- **A PR build is an `OeProjectBuild`** with `trigger = pull_request`, `Branch` = head ref,
  `pull_request_number`, `head_sha`, `check_run_id`, no pipeline and no user, all apps
  selected. It rides the existing `ReleaseImportQueue` through a new
  `ReleaseImportSource.PullRequestBuild` case so its symbols resolve and its Release
  ingests exactly as a manual build's do.
- **Supersession.** A `GitHubWebhookQueue` keyed on `(installation, repository, PR)`
  records the latest head SHA per key; a job whose SHA is no longer the latest is skipped
  when dequeued, and an in-flight build for the same key is cancelled through a linked
  token the compile loop already honours. One build per PR head at a time.
- **Diagnostics become rows.** `alc`'s `path(line,col): severity CODE: message` lines
  are parsed into `oe_project_build_diagnostics` (build, repository, path, line, column,
  severity, code, message) for every build, PR or manual. The check run posts them as
  annotations in batches of 50 (GitHub's cap per request), and the build page shows the
  count.
- **Check run lifecycle:** `in_progress` when the build starts, `completed` with
  `success` / `failure` (any compile error) / `neutral` (build could not run, e.g. no
  symbols), and a summary naming the apps compiled. `checks: write` is the new App
  permission this needs.
- **No MCP surface.** There is no user.

**As built**

- **The webhook secret is its own resolver, not part of the App.**
  `SystemSettingsService.ResolveGitHubWebhookSecretAsync` reads and decrypts only
  `github_webhook_secret_encrypted`, deliberately without requiring the App id or
  private key the way `ResolveGitHubAppAsync` does. The signature check is the first
  thing an anonymous request meets and has nothing to do with whether tokens can be
  minted; null there means every delivery is refused, which is the safe direction.
  Its own Data Protection purpose, redacted by `AuditInterceptor`, cleared by the
  same three-branch clear/set/keep the client secret uses, and wiped with the App id
  like everything else on that row.
- **The Webhook URL is read from `PublicOrigin`, unlike the Setup and Callback
  URLs.** Those two are copied by an operator whose browser is already on the right
  host; GitHub reaches the webhook from the internet, so behind a reverse proxy the
  page's own host can be the wrong answer. With `PUBLIC_BASE_URL` unset it falls
  back to the request host, which is what the sibling addresses have always used.
  The walkthrough grew a step for the `pull_request` event subscription and a clause
  for the `checks` grant: both are ticked on GitHub, and leaving either out makes the
  gate silently never fire.
- **The endpoint touches nothing.** `POST /github/webhook` resolves the secret,
  verifies the HMAC, parses the payload and writes to a channel - no organisation is
  resolved and no row is read or written on the request thread. Every response
  carries a body, including the 401s, because `UseStatusCodePagesWithReExecute` would
  otherwise rewrite them to 400 in GitHub's delivery log. A payload we cannot read
  (no installation, missing fields, not JSON) answers 204 rather than 4xx: GitHub
  would retry a 4xx forever and there is nothing on our side to fix. The rate limit
  is a fixed 300 per minute per source address.
- **The queue does supersession itself rather than using the dedupe gate.**
  `JobQueue<TJob, TKey>`'s gate would coalesce a *new* head into the *old* build,
  which is the opposite of what a reviewer wants. So `GitHubWebhookQueue` records the
  latest head SHA per `(installation, repository, pull request)` and holds the
  `CancellationTokenSource` of the build in flight for that key: announcing a newer
  SHA cancels the running build, and a job dequeued for an older SHA is skipped. A
  key it has never heard of counts as current, so a restart's lost bookkeeping
  builds rather than refuses. The record only moves forward: each delivery carries the
  pull request's `updated_at`, a head older than the one recorded is not announced, and
  the swap is a compare-and-set, so two deliveries handled at once (GitHub does not
  promise order) cannot leave the older head as the latest (#1120); a built head is remembered
  for the three days the resend sweep looks back, so a late redelivery of an older one is still recognised. The superseded build is recorded as failed with
  "Superseded by a newer commit on the same pull request" - the newer job carries
  its own check run.
- **No durable job row for a pull-request build.** `StartPullRequestBuildAsync`
  enqueues with `JobRowId: 0` and writes no `oe_import_jobs` row, so the startup
  reconciler never resumes one. By the time a restarted process got to it the head
  may have moved, and re-running would complete a check run about a commit nobody is
  reviewing. Instead, on its first pass after startup `GitHubWebhookRecoveryScheduler`
  marks every pull-request build left queued or building by the previous process as
  failed ("The workbench restarted before this build finished") and completes its check
  run as `neutral` with the same words, so the pull request is not left spinning. The
  next push is the recovery (#1121).
- **The organisation is found by walking, not by querying across tenants.**
  `GitHubPullRequestBuildWorker.ResolveOrganizationAsync` reads `organizations` (no
  tenant filter, so no bypass), then enters an `AmbientOrganizationScope` and a fresh
  DI scope per organisation and asks `GitHubConnectionService.GetStatusAsync()` under
  that organisation's own filter, stopping at the first installation id that matches.
  Pending organisations are skipped, as the sweeps skip them. **No
  `IgnoreQueryFilters()` was added anywhere in this issue**; the baseline test is
  unchanged.
- **Repository matching is on a normalised clone URL** - host and path, lower-cased,
  no scheme, no `.git`, no trailing slash, and scp-style remotes folded in - because
  the same repository is entered by hand in several spellings. Every distinct
  solution that tracks it gets its own check run and its own build; one solution
  failing to start does not stop the others.
- **`ProjectBuildOptions` carries what makes a build not-manual** (the repository
  under review, the head SHA, the installation token) rather than three more
  parameters on `BuildAsync`. The pull-request repository is cloned as usual and then
  `git fetch --depth 1 origin <sha>` + `git checkout --detach <sha>`; the head is
  normally on a branch the blobless single-branch clone did not follow. A commit that
  has been force-pushed away between the delivery and the fetch fails that repository
  the way a clone failure does, not the whole build.
- **The installation token travels in the same `http.extraHeader` shape a PAT
  does**, reusing `BasicAuthHeaderValue`'s `x-access-token:<token>` form, so nothing
  about how git is invoked changes. Every GitHub repository of the solution uses it,
  not only the one under review - a webhook build has no user, so there is no
  personal token for the others either. A non-GitHub repository in the same solution
  is skipped with a plain reason rather than a token error.
- **Diagnostics are parsed for every build, manual included.** `AlcOutputParser` is
  static and I/O-free; it reads the `path(line,col): severity CODE: message` shape,
  drops the trailing `[project]` the compiler sometimes appends, and keeps a Windows
  drive letter's colon out of the split. Paths are made repository-relative against
  the clone root, because an absolute build-machine path matches no file GitHub knows
  and the annotation is silently dropped. Rows land in
  `oe_project_build_diagnostics` beside the logs, on the success path and the failure
  `finally` alike, and the pipeline build card shows the counts. The new table is
  listed in `TenantTableCatalog.ContentTables` right after its parent, so a
  per-tenant restore puts the rows back instead of leaving them cascade-deleted -
  the schema tests catch exactly that omission.
- **Three conclusions, and the third is the interesting one.** `success` when the
  build is ready with no error diagnostics; `failure` when the compiler reported an
  error; `neutral` when the build could not run at all (no symbols for the declared
  application version, no compiler, the commit gone) - nothing was learned about the
  code, so a red X would be a claim we cannot support, and the summary says what
  stopped it. Annotations go up in batches of fifty, GitHub's cap, and only the first
  batch carries the conclusion so `completed_at` is stamped once.
- **Reporting is best-effort throughout.** A check run GitHub refuses (the missing
  `checks: write` grant, most often) is logged and the build carries on with
  `check_run_id` null; a build with no check run is still a build, still ingests, and
  is still visible in the workbench. The reverse is not true: a build that fell over
  because GitHub was unreachable would be a missing answer, which is worse.
- **`details_url` points at the Solution** (`/solutions/{id}`), not at a per-build
  page - there is no route for one, and a pull-request build has no pipeline whose
  page it could use. It is omitted entirely when `PUBLIC_BASE_URL` is unset, since a
  link to `localhost` is worse than none.

**Member forks.** Refusing every fork turned out to refuse the ordinary case too: a
consultant who works from a personal fork of the customer's repository, which is a normal
way to work in a GitHub organisation, got no answer on any pull request. A fork is now
built when three things hold, and all three are needed.

- **GitHub calls the author a member.** `pull_request.author_association` is `MEMBER` or
  `OWNER`. That is GitHub's own verdict on who the person is to the repository, and the
  delivery carrying it is HMAC-verified, so it is worth reading - `COLLABORATOR`,
  `CONTRIBUTOR`, `FIRST_TIME_CONTRIBUTOR`, `NONE` and the field being absent are all read
  as no.
- **The fork is the author's own.** `pull_request.head.repo.owner.login` equals
  `pull_request.user.login`, case-insensitively. A fork's owner can hand push rights to
  anybody, so a member opening a pull request from a third party's fork is still somebody
  else's code arriving under a member's name, and it is refused with its own log line.
- **The membership still holds at build time.** `author_association` is stamped when the
  pull request is opened and re-used by every later `synchronize`, so somebody who left the
  organisation in between still arrives labelled `MEMBER`. The worker therefore asks GitHub
  again, on the installation token, through
  `GitHubAppClient.InstallationSeesOrgMemberAsync` (`GET /orgs/{org}/members/{username}`,
  a new `GitHubAppClient.Members.cs` partial): 204 is yes, and 404, the 302 GitHub sends a
  caller who is not itself in the organisation, and GitHub not answering at all are all no.
  **An answer we could not get is a refusal** - the cost of guessing wrong is a stranger's
  code compiled on the customer's installation. The `Members: read` grant the App has
  carried since phase 1 is what makes the call possible.

The check happens after the organisation is resolved and **before any check run is
opened**, so a refused fork leaves nothing spinning on the pull request; the workbench
simply says nothing, which is what it already does for a repository no solution tracks.
A same-repository pull request never makes the call, so nothing about the ordinary path
costs an extra request on the organisation's rate limit.

The clone is unchanged. `ProjectBuildService.CheckoutCommitAsync` already runs
`git fetch --depth 1 origin -- <sha>` against the *base* repository's remote, and GitHub
advertises the pull request head there as `refs/pull/N/head`, so the fork's commit is
reachable without ever adding the fork as a remote or handing a token to it. That also
keeps the credential story intact: the installation token is only ever presented to the
repository the organisation actually installed the App on.

What the reviewer sees says where the code came from: the check-run summary carries
"Built from {author}'s fork." The author rides along on the in-memory
`ReleaseImportSource.PullRequestBuild` job rather than on `oe_project_builds` - it exists
for the length of one build and needs no column, so this change has no migration.

**Review fixes.** The gate as first written would have failed on a default deployment,
and it accepted work it should not have. What changed:

- **A null is not an absent field.** Request bodies are serialised with
  `DefaultIgnoreCondition = WhenWritingNull`, so a check run with no details URL and an
  annotation with no code leave the property out rather than sending `null` - GitHub's
  check-run schema answers 422 to the second, which on a deployment that has not been told
  its own public address is every check run there is.
- **Fork pull requests from outside the organisation are not built.** Anyone on GitHub can
  fork a public repository and open a pull request against it; building one would clone and
  compile a stranger's code on the customer's own installation token, on a machine holding
  that organisation's symbols. The webhook parser reads `pull_request.head.repo` and answers
  204 when the head repository is not the repository the delivery is about, logging it at
  Information. A fork belonging to a *member* of the connected organisation is the one
  exception, added afterwards and described under **Member forks** below; there is still no
  opt-in for anybody else's.
- **What reaches git is checked before it gets there.** The head SHA must match
  `^[0-9a-f]{7,40}$` and the head ref may only contain `A-Za-z0-9._/-` and may not start
  with a dash; `git fetch` gets a `--` before the revision. `git checkout` deliberately
  does not - a `--` there turns the revision into a pathspec and git refuses it - so the
  same SHA check is repeated in `ProjectBuildService` at the boundary that actually runs
  git.
- **Supersession has no window.** The worker re-asks `IsLatest` immediately after
  registering its cancellation source, because a newer head announced between the enqueue
  and that registration would have found nothing to cancel; the stale build is recorded as
  superseded and says nothing on GitHub, since the newer job owns its own check run. The
  endpoint announces only after a successful enqueue, so a delivery that was refused cannot
  cancel the build that is running. `EndBuild` evicts the newest-head entry when the head
  just built is still the newest, so the map does not grow for the life of the process.
- **The queue refuses rather than waits.** The webhook runs on a request thread GitHub is
  timing, so a full channel is answered with 503 and a body ("Busy; the delivery will be
  requested again") instead of blocking.
- **A refused delivery is asked for again (#1121).** GitHub does not resend a delivery
  it logged as failed - a 503 from a full queue, a 413, a 5xx, or no answer at all while
  the app was down; it waits for somebody to press Redeliver. So
  `GitHubWebhookRecoveryScheduler` does that every five minutes: it reads the App's
  delivery log (`GET /app/hook/deliveries`, as the App), and for each event the endpoint
  acts on (every `push`; `pull_request` opened, synchronize, reopened and closed) whose
  attempts all failed it asks GitHub for one more (`POST /app/hook/deliveries/{id}/attempts`).
  It looks back at most three days (what GitHub keeps), asks for no more than the webhook
  queue has room for (half its capacity, less what is waiting), stops after five attempts
  at one event, and asks in the order the events first failed. A 4xx other than 403, 408,
  413 and 429 is not resent: that is a delivery we read and turned away. A resent push is
  safe because the push path ignores a push it has seen or one older than the recorded
  head. The pull-request path has no such guard - the endpoint would take a resent older
  head as the newest and cancel the build of the real one - so a pull-request build
  delivery is resent only while GitHub still reports its head as the open pull request's
  head (read from the logged payload, then `GET /repos/{owner}/{repo}/pulls/{n}`).
  Attempt counts are in memory, so a restart allows five more. An attempt is counted only
  once GitHub takes the resend: a 404, 410 or 422 settles the event; a 401 or a 403 that is
  not rate limiting is the App being turned away, so it leaves that event and the rest of
  the sweep for the next one; a 5xx, a timeout, rate limiting or no answer leaves the event
  for the next sweep and moves it behind the events GitHub has not refused, and the sweep
  stops once two different events have been refused that way (#1175). Each sweep reads at most twenty pages: the newest stretch back to where the
  last complete read began, then whatever older stretch an earlier sweep's page budget
  did not reach, resumed from its cursor; failures it found but did not get to are carried
  to the next sweep by id rather than by reading the window again.
- **A check run is never left spinning.** The run is opened before the build is queued, so
  a failure between the two completes it as `neutral` with the reason; and a delivery that
  arrives while a restore is in flight is held and re-queued rather than reaching the
  database (the webhook route stays open through maintenance on purpose, because GitHub
  disables a hook whose deliveries keep failing).
- **The run is decided on the repository under review.** A solution can track several
  repositories and a pull request is about one of them: diagnostics are filtered to the
  `oe_project_repositories` row whose normalised clone URL matches the delivery, the
  conclusion is that repository's, and the others are counted in the summary as "N errors
  in other repositories of this solution" without failing the run. Annotations are capped
  at 200 (four of GitHub's batches) and the summary says how many were left out.

### Building a pull request again

A pull-request build that hangs, or whose check run GitHub never took, used to leave the
check spinning until somebody pushed again or the workbench restarted, and an
organisation ruleset that requires `AL Workbench / Build` then blocked the merge. Three
things now get it going again, all of them through the ordinary pull-request path:

- **Re-run on GitHub.** The App receives `check_run` and `check_suite` with action
  `rerequested` when somebody presses Re-run on one of its checks. The endpoint queues a
  `GitHubRerunRequestJob` (the commit, the App id and the pull requests GitHub listed) and
  answers every other check event with 204. The worker acts only on its own App's checks,
  reads each pull request again (`GET /repos/{owner}/{repo}/pulls/{n}`, installation
  token) and, when the commit the check was about is still its head, builds it at once.
  A Re-run on an older commit builds nothing: the newest commit has its own check. GitHub
  lists only pull requests whose branch is in the repository itself, so a Re-run on a
  member's fork asks for nothing. **The App must subscribe to the "Check run" and "Check
  suite" events** (App settings, Permissions and events); without them GitHub sends
  nothing and Re-run stays a no-op.
- **"Build a pull request again" on the Repositories list.** A row's menu lists the
  repository's open pull requests (GitHub's first 50, newest first) with how each one's
  newest build here went, and builds the one picked at its current head. Listing is for
  anyone who can see the solution; building needs the same rights as a manual build, and
  the action is only offered on solutions the person manages. It builds that one solution
  only: a repository an older solution still shares (#1200) keeps its other builds.
- **A stuck build is closed.** Every five minutes `GitHubWebhookRecoveryScheduler` fails a
  pull-request build that has been building for more than three hours or waiting for
  more than twelve, completes its check run as `neutral` saying how to build it again,
  and stops the run if this process holds it. Three hours is well past a clone and a
  compile at their own time-outs; twelve allows for a long queue of builds on a small
  machine. Neither is a setting.

A pull request read again goes through `GitHubPullRequestJobReader`, the reader the
webhook delivery uses, so the fork and git-safety rules are the same, and then through
the branch rule and "no extension changes" like any delivery. Asking again stops the
builds of that pull request still running even though the head has not moved (a second
delivery for the same head does not): every solution's for a Re-run, the one solution's
for the Repositories action. The stopped run, and a build of the same commit still
waiting for a worker when it starts, find a newer build of their commit, are failed as
stopped to build again and close their own check runs as `neutral`, so nothing spins
beside the new one.

A build's finish is one conditional write that only moves a queued or building row, so
when the sweep and the run finish the same build, the first one stands. A run the sweep
closed (while it waited, or in the index work a stop does not reach) leaves the build and
its check run as the sweep left them, completes no check and merges nothing, and fails
its release with the sweep's message.

### Branch watching (#963)

Named user: a consultant who merged two pull requests this morning and wants to know,
without opening GitHub, whether the customer's pipeline has a build of them yet.

A build pipeline watches one branch, and the workbench knows when that branch has moved
past what the pipeline last built. **Nothing builds on push** unless the pipeline asks
for it (see "Building on push (#1079)" below). This is the engine for an indicator (the
surfaces are #964): a person reads it and decides whether to press Build. Nothing polls GitHub either: pushes are free and
immediate, and a deployment whose App is not subscribed simply has no heads.

- **A branch on the pipeline.** `oe_pipelines.branch` (nullable; null is each
  repository's default branch, which is what a build took before). Edited in the pipeline
  editor; `PipelineService` holds it to git's ref-name rules over the alphabet
  `A-Z a-z 0-9 . _ / -` (`GitBranchName`), and the field's `pattern=` mirrors the rule, with
  a test running both against the same names. A manual build snapshots the branch onto
  `oe_project_builds.branch` when it is queued, as it already snapshots the extension
  selection, and the clone passes `--branch <name>` - re-checked against the same rule at
  the boundary that runs git. A repository without that branch fails its clone with git's
  own message, like any clone failure. A pull-request build ignores the pipeline's branch
  and keeps its own head. The extension picker's discovery clone still reads the default
  branch.
- **The `push` event.** The endpoint reads `refs/heads/*` pushes into a `GitHubPushJob`
  (tags and other refs are 204), holding the SHA to a full 40-hex object id and the branch
  to the same rule. It carries `forced`, `deleted`, the pusher, `repository.pushed_at`,
  `repository.default_branch`, and the last ten of `commits[]` (GitHub lists at most
  twenty), messages clipped to 500 characters. It rides the same `GitHubWebhookQueue`
  (the queue's element type is now a small `GitHubWebhookJob` hierarchy; supersession is
  still only about pull-request builds), and `GitHubPullRequestBuildWorker` resolves the
  organisation by installation id exactly as for a pull request - the same per-org ambient
  walk, **no `IgnoreQueryFilters()`** - then hands it to `GitHubBranchActivityService`.
  Repository matching is the same normalised clone URL, now shared by both paths
  (`GitHubRepositoryMatch`). A push for an installation nobody connected is dropped
  with a Debug log. A push to a repository no solution tracks records nothing, but
  still refreshes any template module copied from that branch (#1415; see
  `templates-and-seeding.md`, "Modules from a GitHub repository").
- **`oe_repository_branch_heads`**: one row per solution repository and branch
  (`project_repository_id`, `branch`, unique together), upserted per push: `head_sha`,
  `pushed_at`, `pusher_login`, `forced`, `commit_count` (what the last push listed),
  `commits_json` (up to ten `{sha, message}`, oldest first), `is_default_branch` and
  `deleted_at`. A push that fast-forwards from the stored head appends to the commit
  list; a forced push, a recreated branch, or a push whose `before` is not the stored head
  replaces it. A deleted branch keeps its row with `deleted_at` set (and the commit it last
  pointed at), and a later push to it clears the mark. `is_default_branch` is not in the
  issue's column list: it is how a pipeline with no branch knows which row to read, and
  every push re-marks it, so a default-branch rename follows on the next push. Two
  solutions tracking one repository each get their own rows.
- **`oe_repository_merged_pull_requests`**: `project_repository_id`, `number` (unique
  together, so a redelivery updates rather than duplicates), `title`, `base_branch`,
  `merge_sha`, `merged_at`, `author_login`. No fork check on this path: nothing is cloned or
  run, and whatever merged is in the repository regardless of where it was written.
  `opened` / `synchronize` / `reopened` keep queueing builds exactly as before.
- **`BuildFreshnessService.GetAsync(pipelineId)`**, gated on the solution's visibility like
  the pipeline pages, returns one entry per repository of the solution: the watched branch
  (the pipeline's, or the head marked default), the stored head, the commit the pipeline's
  last `ready` build pinned in that repository (`oe_project_build_repo_commits`), and a
  state, decided in this order: `BranchGone` (the head row is marked deleted),
  `NeverBuilt` (no successful build of this pipeline pinned a commit there - including a
  repository added since), `Unknown` (no head stored for the branch), `UpToDate` (same
  SHA), otherwise `Ahead`. Comparison is by SHA only. For `Ahead` it adds, best effort, the
  merged pull requests into that branch since the built commit's committer date (the
  built commit's own merge excluded by SHA), and the stored commits after the built one,
  both newest first, with `CommitsComplete` false when the built commit is not in the
  stored list - after a force push, or more than ten commits later. The head's `forced`
  flag is passed through so a surface can say why a count would be meaningless.
- **Both tables are restorable tenant content** (`TenantTableCatalog.ContentTables`, right
  after `oe_project_repositories`): nothing can recompute them, since nothing polls.
- **The App must subscribe to Push.** The site-admin GitHub page says so beside the
  Webhook URL, and the walkthrough's subscription step now names Push and Pull request.
  Without Push every repository reads `Unknown`, and nothing else changes.

**The surfaces (#964).** Named user: the same consultant, opening the Builds list in the
morning to see which customers need a build before today's deployments. The per-repository
answer folds into one sentence per pipeline (`PipelineFreshnessSummary`, strongest first:
any repository ahead, a deleted branch, no successful build, a repository missing from the
last build, up to date; a repository whose head is unknown says nothing either way), drawn
by the shared `FreshnessLine`: "Up to date with main", "3 commits ahead on main, 2 hours
ago", "2 pull requests merged since build #118" (preferred when merged pull requests are
stored), "main was force-pushed since build #118" (never a count after a force push, nor
when the stored commits do not reach back to the build: then "New commits on main since
build #118"), "No successful build yet" (the issue said "Never built", which read as a contradiction beside a failed build), "Branch main no longer exists", or nothing.
When every repository that is ahead already has a queued or running build of the pipeline
that will build its new head (a build on push of that exact commit, or a build somebody
started after the push), the sentence is "Building the latest commit on main" instead, and
the pipeline is not ahead: there is nothing for anybody to start (#1128). A preview check
does not count.

- **Builds list**: the sentence under the pipeline's name. A disabled pipeline is never
  ready to build, here or on the dashboard: it refuses Build, so it is not asked for (#1551).
  An ahead pipeline with no build already queued or running takes the warning keyline, a **Build** button beside the sentence (outline, not in the kebab-only actions cell, and
  only for someone who manages the solution) and the **Ready to build** tab
  (`?show=ready`). Build queues the build and stays on the list.
- **Pipeline page**: a **Branch** card above the latest build, per repository: the branch,
  the latest commit (short SHA linking to GitHub, pusher, time), the commit the last
  successful build used, then the merged pull requests (or the pushed commits) in between,
  each linking to GitHub; after a force push or a partial list, a link to GitHub's
  comparison of the two commits. No card when nothing is known. Build in the head stays
  the only primary action.
- **Pipelines dashboard**: a **Ready to build** tile after Failed builds (warning tone when
  above zero, landing on the list's tab) and one "Needs attention" row per ready pipeline
  ("CRONUS Base is 3 commits ahead of its last build"), linking to the pipeline's page.
- `BuildFreshnessService.ListAsync` answers every visible pipeline in a fixed number of
  queries for the list and the dashboard, with whether the caller may build each.
- The handoff sheets have no line, card or tile for this yet; all three are composed from
  `.cell-stack`, `.card` + `.kv-grid` + `.meta-item`, and the dashboard's `.cue`, for the
  design project's next round.

### Building on push (#1079)

Named user: a developer on a customer team who pushes several small fixes to `test` in an
afternoon and wants a build of each one waiting on the pipeline, without pressing Build
after every push.

A build pipeline can opt in to **building automatically when new commits are pushed**
(`oe_pipelines.build_on_push`, off by default and off for every existing pipeline; a
checkbox in the pipeline editor). Mads chose one build per push on 2026-10-06:

- **One build per push, not per commit.** A push that carries five commits is one build, at
  the commit the push left the branch on (`oe_project_builds.head_sha`, plus
  `head_repository_id` naming which of the solution's repositories it belongs to). The
  solution's other repositories clone the pipeline's branch as usual. Intermediate commits
  of one push are never built.
- **Queued, in order.** A build on push is not refused while another build of the pipeline
  runs (#1072): it is queued behind it. The import worker runs one build at a time in queue
  order, so a run of pushes gives a run of builds, each at its own commit, and the build
  history holds one build per change. A build on push that is still waiting does hold up a
  manual build, by the same rule as any other. Past five waiting builds on push for one
  pipeline (`ProjectBuildImporter.MaxWaitingPushBuilds`), a push moves the newest waiting
  build onto its commit instead of adding a sixth, so a long rebase pushed piecemeal cannot
  fill the queue and the branch's latest state is still built. A build the worker has
  started is never moved.
- **Checked again when its turn comes (#1112).** A build on push or a nightly preview
  check that waited is refused as it starts if the pipeline has since been deleted, the
  setting turned off, someone else has taken the automatic builds over, or the person it
  runs as is no longer active or can no longer manage the solution
  (`ProjectBuildService.EnsureAutomationStillOnAsync`). Their access on GitHub is asked
  again too (#1990): when GitHub cannot say, the App is gone, or they can open none of
  the repositories, the build is refused the same way, with that as its reason. The build fails with that reason
  and clones nothing. Such a refusal sends no build email and is not the build the next
  one is compared with. Only the first run is held to the pipeline's settings: Retry or
  Recover symbols on a finished build is a person's own choice and runs as them, and like a
  build by hand it is refused as it starts only if that person is no longer active or can no
  longer manage the solution (#1551).
- **What does not build.** A forced push (it may have removed others' work, so a person
  decides), a deleted branch, a push to any other branch, and a redelivery of a push whose
  commit this pipeline already built on push. A pipeline with no branch builds pushes to
  the default branch GitHub names on the delivery. GitHub repositories only: pushes arrive
  by GitHub webhook, and Azure DevOps would need polling or a service hook.
- **A push that changes only documentation.** When every file the push's commits added,
  changed or removed is Markdown (`.md`, `.markdown`), `.gitignore`, `.editorconfig`,
  `CODEOWNERS`, `LICENSE` / `LICENSE.txt`, or anything under the root `.github/` folder
  (`DocumentationPaths`), and the pipeline already has a build (queued or finished, not
  failed) of the commit the push started from, it is not built, so no deployment is
  prepared either: the apps would compile the same. Mads asked for this on 2026-10-09. It
  errs towards building. Everything not on that list counts (`app.json`, `.al`, `.xlf`,
  images a logo may point at, `.vscode/`, and `.gitattributes`, which can change the bytes
  a clone checks out), and so does any push the payload cannot vouch for in full: no
  commits listed (a new branch at an existing commit), a commit without its file lists, or
  twenty or more commits. Asking whether the starting commit was *built*, not merely
  recorded, is what keeps code from going unbuilt when the push before was forced,
  refused, missed, still in flight, or made before building on push was on. The known gap
  is Markdown inside a folder an app packages through `resourceFolders`, accepted as rare.
  The push is still recorded, so the pipeline page shows the branch ahead of its last build.
  Only building on push skips; Build and the nightly preview check are unchanged. #1953
  widened this to any push that changes no extension; see "Builds that change no extension".
- **Whose identity.** The build runs as **the person who last saved the pipeline with
  building on push on** (`build_on_push_by_user_id`), the way a deployment pipeline's
  "deploy without approval" follows whoever saved it, so one manager cannot repoint a
  pipeline and have it clone with someone else's access. Adding a repository to the
  solution, of either provider, or changing one's address, likewise makes whoever saves it
  the person building on push and the nightly preview check run as, on every pipeline of
  the solution (`ProjectService.FollowRepositoryChangeInPipelinesAsync`); a build already
  waiting as the previous person is then refused when its turn comes; such a refused build
  does not count as having built its commit, and neither does a build refused at pickup
  for any other reason: a redelivery of that push from GitHub builds it as the current
  run-as person; otherwise it waits for the next push or a manual Build. Nothing
  re-queues it on its own (#1551). When the new person
  has nothing to clone one of the solution's providers with, the pipeline shows it as
  paused straight away. As with the nightly preview check,
  the access check, the name on the build and its notifications are theirs. The clone
  credential is the GitHub App's installation token, used only after GitHub has said,
  per repository, that their linked account can still read it (#1990;
  `CloneCredentialResolver.ResolveForAutomationAsync`, and "the same writes when nobody
  is at the keyboard" in `github-integration.md`): their standing in the repository keeps
  the builds running, not a sign-in that lapses, and nothing runs with nobody's permission
  behind it. The build log names the source as the AL Workbench GitHub App. A repository
  outside the installation, an Azure DevOps one, and a person with no linked GitHub
  account still clone with that person's own credential (their connected GitHub account,
  then their build token). When that person is gone, can no longer manage the solution,
  has nothing to clone with, or can no longer read any of the solution's repositories on
  GitHub, the push is not built and building on push is **paused** with the reason
  on the pipeline page; losing one repository of several leaves that repository out of
  the build, which says so in its log, and a push GitHub could not answer for is skipped
  without pausing and put back on the queue once, two minutes later
  (`GitHubPushJob.Retried`) (`build_on_push_blocked`), where anyone who manages the solution can
  take it over ("Resume with my access"); saving the pipeline does the same. The
  next push that starts a build lifts the pause.
- **An ordinary pipeline build otherwise.** Trigger `push`; numbered and published like a
  manual build (build versioning, GitHub release, #934's prepared deployment), compared
  with manual builds for "build is failing / fixed" notices, and shown on the dashboard
  with the pipeline as the actor. Builds are resumed after a restart like any pipeline
  build, at the same commit.

## #631 Translation memory from every .xlf in the organisation's repositories

Named user: a translator who wants the organisation's past translations to surface as
suggestions without anyone uploading anything.

**Decisions**

- **Scope is tracked repositories inside the connected GitHub organisation**, not the
  whole installation. Tracking a repository as a solution is the organisation's own act
  and is the gate an installation-token read needs.
- **One recursive tree read per repository**, filtered by `TranslationFileRules`; only
  blobs whose SHA differs from the last ingested one are read. A new table
  `translation_memory_sources` (`repository`, `path`, `blob_sha`, `last_ingested_at`,
  `unit_count`) carries that state. Files GitHub will not inline are read through a new
  `GetBlobAsync` (raw blob by SHA); a truncated tree is logged and skipped.
- **Attribution is two new nullable columns** on `translation_memory`:
  `source_repository` and `source_path`, plus `Origin` set to "{repository} / {folder}".
  The unique pair index is unchanged, so a pair seen in two files keeps the most recent
  file's attribution - "where did this come from" has one answer, and it is a real one.
- **A Private solution's pairs stay with the people who can see it** (#1252). The ingest
  still reads every tracked repository, so the solution's own team is offered its
  translations; suggestions, pre-translate and the memory search leave out any pair
  attributed to a repository that only solutions the reader cannot see track (deleted
  ones included). A repository a visible solution also tracks is not hidden - the reader
  can already see it, and the pair is the same whichever file taught it last. A
  Translator save to a repository records that repository too (#1324), so a pull
  request that is never merged - and so never read by the ingest - does not leave its
  pairs visible to everyone. "Export a copy" of a file opened from a repository teaches
  the memory nothing (#1540), also after a page reload, because the browser's session
  record keeps the file's repository and path: the export endpoint has no repository to attach, so its
  pairs would be visible to everyone; Save to repository and the ingest of a copy
  committed by hand learn the same units with the repository named. Pairs saved before
  #1324 are not backfilled (their
  `Origin` is only the file name) and stay visible; and the comparison is against each
  Solution's stored repository URL, so a repository renamed after it was tracked is
  matched by its old name.
- **The ingest runs daily** (`TranslationMemoryIngestScheduler : PolledScheduler`,
  `DISABLE_TRANSLATION_MEMORY_INGEST_SCHEDULER=1`), per org through the ambient loop,
  and **on demand** from the admin Translation memory page ("Refresh from
  repositories") behind a loading state. It feeds `TranslationMemoryService.UpsertAsync`
  exactly as an import does and never fails the caller.
- **Suggestions say where a match came from**: the chip's caption becomes
  "from {repository} / {folder}" with a link to the file on GitHub when the entry has a
  source. `MemoryEntryView` and the MCP `TranslationMemoryHit` gain the two fields.

**As built**

Seven things settled while building it.

**The generated `.g.xlf` is skipped without being read.** `TranslationFileRules` already
tells a source file from a translation, and a `.g.xlf` holds every string with no
translations in it - so the parser would yield nothing from one. Reading it would cost a
call per extension per night to learn nothing, so the ingest filters it out of the tree
listing rather than downloading it and discovering that.

**The tree and the file reads are taken at `HEAD`, not at a branch name we looked up.**
GitHub resolves `HEAD` to the repository's own default branch server-side, so this is the
same branch a build clones, costs one call fewer than asking the repository what its
default branch is called, and cannot go stale when somebody renames it. The same reasoning
gives the "From" links their shape: `https://github.com/{repo}/blob/HEAD/{path}` needs no
stored branch and survives a rename, so no column carries one.

**A truncated tree suspends the deletion half of the sweep, not the learning half.**
GitHub caps a recursive listing and says so. Learning from the part that came back is
strictly better than learning from none; but treating the files it did *not* list as
"gone" would throw away their recorded blob shas and make the next night re-read the whole
repository. So a truncated listing still ingests, and simply skips the removal pass.

**`GetFileAsync` was returning an empty file where it promised null.** Its own comment
said a file too large for the Contents API to inline comes back as null; in fact GitHub
answers with a complete-looking object whose `encoding` is `"none"` and whose `content` is
`""`, which the method decoded into a file whose text was empty - indistinguishable from a
genuinely empty file. It now returns null unless the encoding is `base64`, which makes the
documented contract true and is what triggers the ingest's fall back to `GetBlobAsync`.
The Translator's own open path gets the same fix for free: a huge file now reads as "not
there" rather than as an empty editor.

**Scope is narrowed twice, and neither narrowing is optional.** The tracked list comes out
of `oe_project_repositories` under the ordinary tenant filter, and each row's clone URL
must also name the connected organisation's login. The installation token can reach every
repository the App was installed on, so without the second check a solution pointing at
`someone-else/their-app` would be read with this organisation's credential. A repository
tracked by two solutions is read once.

**The whole feature adds no `IgnoreQueryFilters()` call.** The scheduler enumerates
`organizations` (no tenant filter on that table), enters the org's `AmbientOrganizationScope`,
and asks `GitHubConnectionService.GetStatusAsync` from the database before spending
anything on GitHub - so an organisation with no connection costs one cached read and no
call at all.

**The page states the two counts a person actually asks about.** "Refresh from
repositories" reports what it read, what it learned, and - only when they are non-zero -
how many files had not changed and how many repositories could not be read. It never
fails: an unreachable GitHub becomes a sentence, and the button is offered only once the
organisation has connected a GitHub organisation, because with nothing connected the only
answer it could give is that nothing is connected. Rendered evidence is
`ALDevToolbox.Tests/Components/AdminTranslationMemoryTests.cs`; a screenshot was not
possible in the build environment.

## #630 Dependency drift: pull requests bumping app.json when a new release is imported

Named user: a consultant who wants to know which customer repositories still target last
year's Business Central after a new release lands in the Object Explorer.

**Decisions**

- **The scan runs when a first-party release reaches `ready`** (the completion point in
  `ReleaseImportService.ProcessReleaseAsync`) and on demand. It reads every tracked GitHub
  repository's `app.json` files through the API on the installation token (the same
  read discovery does), parses them with `AppJsonManifestParser` (extended so dependency
  versions survive), and compares `application` / `platform` against the release and
  `dependencies[*].version` against the well-known-dependency defaults.
- **Drift is a per-org table**, `github_repository_drift` (repository, path, field,
  current, proposed, release id, detected_at), so the Repositories list (Solutions page
  until #1719) can say which repositories are still on 27.x from the database.
- **Open update pull requests** edits the `app.json` in place (only the fields that
  moved, preserving formatting elsewhere) on `aldt/bump-bc-<major.minor>` **with the
  user's token**, one pull request per repository, reused while open. The body says what
  moved and links to the release's compare view (`ObjectExplorerLinks.ReleaseCompare`).
- **Only repositories whose `application` range excludes the new version are proposed**
  by default; the "optional" in the issue is the default because the alternative
  proposes a pull request that changes nothing.
- The check-run combination (#627) comes for free: the pull request is a pull request.

**As built**

- **The table is `github_repository_drift`, and a scan replaces the whole
  organisation's rows.** Not only the rows for the release being scanned: a
  finding against a release that has since been superseded is not something
  anybody should be offered a pull request for, and "replace everything" is also
  what makes drift somebody has fixed by hand disappear on its own. The unique
  index is `(organization_id, repository, path, field)`; `field` is
  `application`, `platform`, `version`, `version-adopt` or `dependency:<app id>`, the id normalised the way
  AL means it (braces and case are decoration). The row hangs off `oe_releases`
  with a cascade, which is why the table is in `TenantTableCatalog.ContentTables`
  rather than excluded as a cache - a per-tenant restore that deleted the
  releases would otherwise take the findings with it and put nothing back.
- **What counts as behind.** `application` and `platform` are compared at
  `major.minor` (`BcArtifactIndex.ToMajorMinor` through `BcVersionComparer`) -
  the wave a repository is on, not a build number nobody typed - and the
  proposal is written in the shape the manifest already used, so `27.0.0.0`
  becomes `28.2.0.0` rather than the release's four-part build. `platform` comes
  from the release's `System` module (publisher Microsoft), `application` from
  its `BcVersion`. Dependencies are compared full-version against the
  well-known-dependency catalogue's default. A manifest with no `application` is
  skipped whole: it states no Business Central to be behind of. So is a
  dependency entry that states no version - there would be nothing to edit.
- **The app's own `version` follows its `application`.** The house convention is
  that an app's Major.Minor say which Business Central it was built for, and the
  pipeline's build numbering only adds to Build, so nothing else would move them.
  When `application` is behind and the app's `version` has the same major as the
  old `application`, `version` is proposed too: the target's Major.Minor with Build
  and Revision back at 0 (`28.2.3.0` on application 28.2 becomes `28.5.0.0` when the
  target is 28.5). A version already at or past the target is never lowered.
- **An app that numbers itself is offered the switch, never given it.** One whose
  major differs (`1.3.0.0` on BC 27) gets a `version-adopt` row instead: the same
  proposal, kept out of the list of what is behind. When a person opens the pull
  request from the Repositories list and any app in it has such a row, a dialog lists
  them with a checkbox, off by default, to switch them in the same pull request. After
  the switch the app follows the convention and the bullet above keeps it in step.
  The automatic run never switches anything: nobody is there to ask.
- **The scan reads the same manifests repository discovery does**, through
  `RepositoryDiscoveryService.ManifestPaths` on one recursive tree read per
  repository, so the two features cannot come to disagree about what a
  repository ships. Which repositories are read is "every GitHub repository a
  live solution tracks, in the connected organisation" - matched to the
  installation's own repository list, so one that is tracked but not shared with
  the App is logged and skipped rather than failing the scan.
- **`ReleaseImportService` takes the drift service as an optional constructor
  parameter** (`DependencyDriftService? drift = null`). DI always supplies it;
  the default exists so a test - or any caller that builds the importer by hand,
  of which there were already four - can ingest a release without standing up
  the whole GitHub stack. The hook runs at both completion points (import and
  amend), only for `Kind == "first_party"`, and swallows everything: the modules
  are in by the time it runs, so an unreachable GitHub is a warning, never a
  failed release.
- **The edit is a byte-level splice, not a re-serialise.** `AppJsonValueEditor`
  walks the manifest with `Utf8JsonReader` and uses `TokenStartIndex` to find
  exactly where a value sits, then replaces those bytes - so key order,
  indentation, comments and a trailing byte-order mark all survive, and the
  reviewer sees a two-line diff. A whole-document `JsonNode` rewrite is kept as
  a fallback for a manifest the walk cannot place a value in; it logs when it
  comes to that, because the formatting is then lost. Before each value is
  written the manifest as it stands on the branch is re-checked, so a repository
  that has moved on since the scan is not pushed back - and a run where
  everything is already current commits nothing and says so.
- **Branches follow the recipe service's rule**: `aldt/bump-bc-<major.minor>`,
  joined while its pull request is open, stepped to `-2`, `-3` past a branch
  whose pull request was merged or closed, and refused after ten. One pull
  request per repository, one refusal never stopping the rest - every repository
  asked for comes back with either a pull request or a reason a person can act
  on.
- **The panel narrows by solution, not by GitHub.** `GetSummaryAsync` drops the
  repositories of solutions the viewer cannot see
  (`ProjectAccess.VisibleProjectPredicate`), which keeps a Private solution's
  repository from being named to somebody not on it - the same rule #629
  follows, decided one step earlier because the answer is already in the
  database and the Solutions page should not cost a call to GitHub per
  repository to render. `OpenUpdatePullRequestsAsync` applies it again before
  writing, and `GitHubRepositoryService.ResolveAsync` is still the gate on the
  repository itself.
- **The customer's environment is the yardstick (#1081).** A repository's
  `application` and `platform` are measured against the Business Central version of the
  production environment of the solution that tracks it - the first by name that is not
  deleted and has a version - because that is what the customer runs; a freshly imported
  wave is not something a repository is behind until the customer is on it. A solution
  with no such production environment is measured against its first sandbox, and one
  with no environment at all is not checked: it is not live yet, so nothing it runs can
  be behind. The release import still triggers the scan, but no longer sets the target.
  `platform` is the environment version's major with a zero minor, since an environment
  reports only its application version. A finding records the environment in
  `environment_id` (cascade, like the release); the panel says per repository which
  environment it was measured against, the pull request names it in its body (only
  when the person can see its solution), and the release compare link is given only
  when that release is the version being moved to. Environment refreshes do not
  rescan by themselves; Check again does, and so does the nightly pass below.
- **`AppJsonDependency` gained `Version` as an optional positional parameter**,
  so every existing caller compiles unchanged.
- **No MCP tool.** `list_dependency_drift` was optional in the brief and is not
  here: the GitHub MCP surface is #633's, and adding a tool to it from this
  issue would have meant editing the same files that issue is rewriting. The
  service method it would wrap (`GetSummaryAsync`) is ready for it.
- **Left out.** No per-repository dismissal - drift is a fact, not a proposal, and it disappears
  when it is fixed. No auto-merge, no compile before opening, no bump of
  anything the catalogue has no default for.

### Opening update pull requests on their own (#1104)

Named user: a consultant responsible for a handful of customers who wants the update
pull request waiting in GitHub the morning after a customer's environment moves to a new
Business Central, the way Dependabot does it, instead of remembering to press the button.

- **Per solution, off by default.** "Open update pull requests automatically" sits on the
  solution's Repositories tab, saved with the rest of the solution, and only shows once
  the solution exists and has a GitHub repository. Per solution because the yardstick is
  already the solution's environment, and customers differ in how they want to be moved.
- **Opened on the standing of the person who turned it on** - the same rule as
  building on push and the nightly preview check (`oe_projects.auto_update_pull_requests_by_user_id`,
  `SET NULL` on delete). Since #1990 the pull request is written by the GitHub App, after
  GitHub has said that person's linked account can still write to the repository, and its
  body names them; a repository outside the installation is still written with their own
  account. When that person is gone, can no longer manage the solution, has no GitHub
  account connected, or can no longer write to any of the solution's repositories, the
  solution says so (`auto_update_pull_requests_blocked`) with "Resume with my access",
  which makes whoever presses it the new person. Losing one repository of several skips
  that one, named in the same place, and the rest are still written. A repository GitHub
  refused shows the same way; the next night tries again either way. A night GitHub
  could not answer on is skipped with nothing shown.
- **Adding a repository takes it over (#1177).** Whoever saves the solution with a GitHub
  repository it did not have before - added, or an address changed - while the setting is
  on becomes the person the pull requests are opened as - the "whoever last saved" rule of
  building on push - so nobody can add a repository they cannot write to and have it
  written to on somebody else's standing. Removing a repository does not change who it
  is. When the new person has no GitHub account connected, the solution shows it as
  stopped straight away, with the same Resume button; nothing is opened as the previous
  person in between. While the list has such an unsaved change, the section tells the
  person that saving will use their GitHub account. Resume refuses a person with no
  GitHub account connected rather than clearing the warning, and the warning is worded
  to the person it is about ("you have not connected your GitHub account").
- **A repository in the connected organisation must be one you can see.** A pull-request
  build clones every GitHub repository on the solution with the installation's token,
  which reaches every repository in the connected GitHub organisation. So whoever adds a
  GitHub repository there to a solution - on create, in the editor, or through "Add
  repository", and also by changing an address - must be able to see it with their own
  connected GitHub account (`GitHubAccessService.CanAccessRepoAsync`). Without a
  connected account, or when GitHub cannot be asked, the repository is refused under its
  row with what to do next. Repositories outside the connected organisation, Azure DevOps
  ones and the ones a solution already has are not asked about. "Create repository" puts
  the repository it just made on the solution without asking: it holds only what that
  person generated, and in an organisation whose members get no access by default they
  may not see it yet. That path is internal to the service, so no page or agent can
  name a URL to skip the check with.
- **`DependencyDriftScheduler` runs once a day, at a time each organisation picks.**
  Administration -> Repositories has "When repositories are checked", a time of day in the
  organisation's display time zone (`organization_settings.repository_check_time`), so the
  builds the pull requests start can have the night (an evening time is the usual pick).
  An organisation that never chose runs at 05:00 UTC, after the environment refresh; the
  page shows that as today's local equivalent and saves nothing until it is changed. A
  chosen time may come before that day's environment refresh, in which case the version
  pull requests follow the environment as the last refresh left it. The pass starts on the
  first five-minute poll at or after the time and may start up to an hour late (a restart);
  an evening time keeps that hour past midnight, and each organisation runs once per local
  date. For every organisation it first reads the workspace files of every repository
  again (below), so a workspace files pull request merged during the day stops showing as
  open; then, for every organisation with an imported first-party release, it rescans (so a
  customer moved to a new version during the day is measured against it, and the
  Solutions panel stays current with nobody pressing Check again), then for each solution
  with either automatic setting on, opens the pull requests of its repositories that are
  behind, in a scope signed in as that person: the update pull requests first, then the
  workspace files ones (below), sharing one pace. Opt out with
  `DISABLE_DEPENDENCY_DRIFT_SCHEDULER=1`.
- **Only its own environment counts (#1177).** A repository two solutions share is measured
  once, against one of their environments. The automatic run of a solution acts only on
  findings measured against one of that solution's own environments, so a customer still
  on 25 is never offered the 27 the other customer moved to. The panel and the button are
  unchanged. To keep that from silencing a solution that asked for automatic pull
  requests, the scan measures a shared repository against a solution with the setting on
  before one without it (then the oldest, as before). When two solutions sharing a
  repository both have it on, only the older one's run opens pull requests there; the
  other's customer is not measured for it.
  Since #1200 a repository can only be added to one solution: adding one another active
  solution in the organisation already has (same provider and normalised URL) is refused
  with the other solution's name. Pairs that already shared a repository before that are
  left alone and keep saving, so the shared-repository handling above still applies to them.
- **Paced, and stopped by a rate limit (#1177).** The automatic run leaves a second between
  the writes it makes to GitHub (GitHub's guidance for requests that create content; its
  secondary limit is about 80 a minute per account) - closing a superseded pull request
  and commenting on it count as two - and the spacing is kept per person across all their
  solutions in one nightly pass. It stops at the first rate-limit
  refusal. The solution does not show that as stopped - there is nothing for it to fix -
  and the person's other solutions wait for the next night too. The button stops at a
  rate limit as well, and says to try again in a few minutes.
- **Each version is offered once per repository.** Every update pull request the
  workbench opens or joins, by hand or not, is recorded in `github_update_pull_requests`
  (repository, version, number, whether it was automatic). The automatic run skips a
  version that has a row and no open pull request, because a closed pull request is
  somebody's answer and GitHub usually deletes its branch with it. The row, not the
  branch, is what decides: like the button, the run walks `aldt/bump-bc-<version>`, `-2`,
  `-3` and joins the first one with an open pull request (so one a person opened as `-2`
  is joined too), stepping past branches with none. A branch with neither an open pull
  request nor a row is a run that failed between creating the branch and opening the pull
  request; it is stepped past like any other, so one failed night never strands a
  version. An open one is joined, never doubled. The button is unaffected: a person can
  always ask again.
- **A newer version supersedes the older automatic pull request.** Once the pull request
  for, say, 29.0 is open, the automatic ones for older versions on the same repository are
  closed with a comment naming the new one, since both edit the same lines. A pull request
  a person opened is theirs to close.
- **Left out.** No email or in-app notification: GitHub already tells the people watching
  the repository. Auto-merge came later, as an organisation setting (#1938, below).

### Merging the workbench's own pull requests (#1938)

Named user: an organisation admin tired of clicking merge on the routine pull requests the
workbench opens. Administration -> Repositories has "Merge the workbench's pull requests
automatically", with one switch for Business Central version updates (`aldt/bump-bc-*`)
and one for workspace file updates (`aldt/workspace-files`). Both off by default.

- **When.** Straight after the workbench's pull-request build of the pull request passes
  (#627), and again every five minutes from `WorkbenchPullRequestMergeScheduler` for the
  ones left open, because a repository's own workflows often finish later. Opt out of the
  second with `DISABLE_WORKBENCH_PR_MERGE_SCHEDULER=1`.
- **Conditions.** Open, from the repository itself (not a fork), into the default branch;
  GitHub says it merges without conflicts and its `mergeable_state` is not `blocked`; every
  check run on the commit has finished as success, neutral or skipped, including the
  workbench's own; any commit status is success (reading them needs the App's Commit
  statuses: Read; without it the pull request stays open and the reason is logged). The
  merge names the head commit, so GitHub refuses it if the branch moved.
- **Visible reasons.** The sweep's own attempts log at Debug; it logs each pull request's
  reason for staying open at Information once, when it changes, so the stored logs say why.
- **Only the workbench's own commits.** The merge uses the installation token, and the
  app may be on a ruleset's bypass list (#628), so a merge it makes could get past
  required reviews. `github_workbench_branch_heads` records the commit the workbench last
  pushed to each of its branches; a branch counts only while every push built on the
  previous recorded one, from a branch created off the default branch. A person's commit
  on the branch, under or over the workbench's, leaves it for a person to merge. Honouring
  `blocked` keeps required reviews and checks in force as well.
- **Merge method.** Squash when the repository allows it, else a merge commit, else rebase.
- **Left out.** GitHub's native auto-merge and required status checks: both need a
  ruleset per repository. Pull requests opened before the setting existed have no
  recorded commit and are not merged until the workbench pushes to them again.

### Builds that change no extension (#1953)

Named user: an organisation admin whose build runner is busy with builds that compile the
same apps again, such as the workbench's own "Update workspace files" pull requests across
dozens of repositories, or pull requests into `test` nobody needs a check on.

- **What counts as a change** (`ExtensionChangeDetector`). A path inside an extension (a
  folder holding an `app.json` at the commit being built, the folders the build finds), an
  `app.json` anywhere (so raising `platform` or `application` always builds), anything under
  a `.alpackages` or `.netpackages` folder anywhere, and `.gitattributes`, `.lfsconfig` and
  `.gitmodules`, which change what a clone checks out. Documentation (`DocumentationPaths`)
  never counts, keeping the gap building on push already accepted. Everything outside
  those (the `.code-workspace`, `.vscode/`, rulesets, scripts, `.github/`) does not.
- **Errs towards building.** The changed files come from GitHub's pull request file list
  (at most 3,000) or the push payload (as for documentation-only pushes, at most 1,000
  paths kept); the extension folders from the recursive tree at the head commit. A list
  GitHub cut short or could not give, a truncated or missing tree, a tree with no
  `app.json` at all, or any failure talking to GitHub builds.
- **Pull requests.** One that changes no extension is not queued; each solution tracking
  the repository gets its check run opened and completed at once as `success`, titled "No
  extension changes". Success rather than neutral because it is a real answer (the
  extensions are the same as the base branch's), and because the auto-merge sweep looks for
  a successful workbench check. A workbench pull request answered this way is merged by
  the sweep (#1938) rather than at once, so the repository's own workflows have minutes to
  register their checks first. A pass that GitHub would not take is built instead, so the
  pull request still gets a check.
- **Pushes.** The documentation-only rule widens to this one: a push that changes no
  extension is not built for a pipeline that already has a build of the commit the push
  started from. The tree is read at most once per push, and only when some pipeline could
  skip. When the commit the push started from was never built (that push was skipped
  itself, as when several workbench pull requests merge one after another, or it came
  before building on push), the pipeline's newest build that did not fail stands in for
  it: GitHub's comparison from that build's commit to the pushed one decides, under the
  same rule, with one call per distinct commit. A comparison that is not `ahead` or
  `identical` (the branch was rewritten), lists 300 files or more, or fails builds. No
  such build at all builds, as before, and a push whose own files change an extension
  builds without comparing. As with the commit the push started from, a build still
  queued counts; if it later fails, the pushes skipped on its strength wait for the next
  push or a manual Build.
- **Which pull requests are built** (`organization_settings.pull_request_build_branches`,
  `pull_request_build_branch_list`, Administration -> Repositories, "Which pull requests to
  build"): all branches (the default), only the repository's default branch, or a listed
  set of branch names (exact, comma-separated). A pull request into another branch is not
  queued and gets its check completed as `neutral`, "Not built", so a ruleset requiring
  `AL Workbench / Build` on that branch does not wait forever; neutral because nothing was
  learned about the code. A delivery that does not name the default branch is built. The
  branch is checked before the file list and read from GitHub as it is now, since a
  delivery that waited or was resent may name a base the pull request has left. A pull
  request moved onto another base branch (`edited` with `changes.base`) is routed again, so
  one retargeted from an unbuilt branch to a built one gets its build; a solution that
  already has a build (not failed) of that commit is not built again, since a build
  compiles the head. A refused `edited` delivery is resent like the other build actions. The list is kept when
  another choice is saved. If the list leaves out the default branch, the workbench's own
  pull requests get a neutral check and are not auto-merged.

### Pull request checks (#1961)

Named user: an organisation admin whose developers sometimes branch off `test` by mistake,
then squash-merge that branch into `main` and take everything waiting on `test` with it.
GitHub has no rule for "this branch was cut from test", so the workbench checks it and
fails its own `AL Workbench / Build` check, which a ruleset can require.

- **Rules are rows** (`pull_request_rules`: kind, base branch, other branch, enabled), edited
  on Administration -> Repositories, "Pull request checks", and saved with the page. Each
  can be switched off without being removed. The kind (`PullRequestRuleKind`, stored by name)
  is what leaves room for more checks; there are three:
  - `NoCommitsFromBranch`, before the build: "Block pull requests into `main` that contain
    commits from `test`" (below).
  - `NoCompilerWarnings`, after the build: a build with no errors but compiler warnings in
    the repository under review fails, "N compiler warnings", with the warnings annotated as
    before. Every warning in the repository counts, not only those in changed files, so a
    repository has to be clean before the rule is turned on. Pull requests only; other
    builds are unchanged.
  - `NotNewerThanProduction`, after the build: the Business Central version the build
    compiled against (`oe_project_builds.bc_version`, Major.Minor) must not be newer than the
    one the solution is measured against on the Repositories list (production, else a
    sandbox, else the version set by hand on an on-premises solution), so what merges can be
    installed there. A solution with none passes. Build versions are raised by the pipelines
    and object IDs by the compiler, so neither is a rule (Mads, 2027-01-01).

  After-build rules run as the build's check is completed (`GitHubCheckRunService.CompleteAsync`),
  only on a pull request build that passed, so they never apply to a pull request the
  branch policy or "no extension changes" leaves unbuilt; they read the pull request's current base from
  GitHub, and a failed one turns the conclusion to `failure`, which the workbench's own
  auto-merge also reads. The base is either a named branch or each repository's default branch (a
  null `base_branch`, the choice offered first), read from the delivery or, when it does not
  say, from GitHub. Every repository a solution tracks gets the organisation's rules; a
  repository without one of the named branches passes.
- **Before anything else.** The before-build rules run first in the routing, before the branch policy and
  the file list, on the base read from GitHub as it is now, and whether or not the pull
  request would be built. A failed rule completes each solution's check as `failure`, titled
  "Contains commits from test", lists the offending commits (ten, newest first) and the git
  commands to rebuild the branch from the base, and queues no build. Pushing to the branch
  or retargeting it runs the check again. A new commit on `test` after the pull request was
  opened is not noticed until the next push.
- **What "commits from test" means** (`PullRequestRuleService`). The commits on the head
  that the base lacks (`compare/main...head`), intersected with the first-parent line of
  `test` back to where it meets `main` (both branches resolved to commits first, then compared,
  so a push in between cannot move either side while the pages are read). That
  line is `test`'s own history: direct commits, pushes, and the merge commits that brought
  work in (including the `refresh-test` merges of `main`), so a branch cut from `test`, or
  one with `test` merged into it, always carries at least one. A feature branch that was
  itself merged into `test` with a merge commit sits off that line, so the usual "merge the
  feature into test, then into main" flow passes. Two cases cannot be told apart and fail:
  a feature branch fast-forwarded into `test`, and a deliberate `test` -> `main` pull
  request; an organisation that promotes `test` wholesale should not add this rule.
- **Errs towards passing.** Each comparison reads at most 1,000 commits, from the newest
  end: squash merges mean `test`'s own commits never reach `main`, so `main...test` only
  grows, and GitHub lists it oldest first. A branch cut from `test` carries `test`'s tip at
  that time, which is among the newest; one cut from further back than that is missed. A comparison GitHub
  refuses or cannot answer passes the rule and is logged: the rule guards against a
  mistake, and a GitHub outage must not stop every build. The rules need no GitHub
  permission beyond the contents read the app already has.
- **The same check without the workbench.** A standalone GitHub Actions workflow doing the
  same intersection with `git rev-list --first-parent` was handed over alongside; it is not
  seeded as a repository standard, since the workbench check covers tracked repositories.

### The Repositories list (#1719)

Named user: a lead developer keeping the customers' repositories current, who wants to see
at a glance which ones are behind and fix them from one place. Most people opening
Solutions are looking up a customer, so the drift card and the "AL repositories on GitHub"
card moved off the Solutions list onto a page of their own, `/repositories`, listed under
Solutions in the sidebar beside Environments. A top-level route like `/environments` rather
than `/solutions/repositories`, which `/solutions/{slug}` would have claimed.

- **One row per repository on a solution the viewer may see**, any provider: repository,
  solution, last build, BC version, app.json, and a row menu. A Private solution the viewer
  is not on contributes nothing. `RepositoryListService.GetAsync` reads the database only.
- **Open pull requests and branches (#1944)** sit beside the name as a glyph and a number
  each, linking to the repository's `/pulls` and `/branches` on GitHub; a dash when there is
  no count, labelled "Not on GitHub", "Not checked" (no check row, which a repository the
  App cannot read never gets) or "Not counted". Both are stored on the workspace files check
  row (`open_pull_request_count`, `branch_count`), read with every check of it, and recounted
  by the webhook worker when a pull request opens, reopens or closes, or a branch is
  created or deleted. A count GitHub refuses leaves the check standing with the last count
  it gave (or unknown, if it never gave one). Each count is one call asking for one item a
  page: the `rel="last"` link's page number is the count, and with no `Link` header the
  body's length (0 or 1) is, so there is no cap. A pull request from a non-member's
  fork is not delivered to the worker when it opens, so it is counted at the next check;
  a whole-organisation check can write back counts it read before a recount, until the
  next delivery or check.
- **Last build** is the newest build that recorded a commit of that repository
  (`oe_project_build_repo_commits`), leaving out pull-request builds and preview checks:
  the column answers "does the branch build".
- **BC version** is the environment drift measures against
  (`DependencyDriftService.YardstickEnvironmentsAsync`: first production by name, else
  first sandbox), shown as `major.minor`. "No environment" when there is none, with no
  warning, since such a solution is not checked.
- **An on-premises solution can set the version by hand.** "Business Central version" in
  the Business Central version updates card on its Repositories tab
  (`oe_projects.bc_version_override`, numbers only, e.g. `25.3`). When set it is the
  yardstick and wins over a linked service tier, because not every customer lets us
  install the gateway and some older tiers report their minor version badly. It is
  ignored while the solution is in Microsoft's cloud, whose environments report their
  own. The list shows it as "Set by hand"; an on-premises solution with neither shows "No
  version", linking to that tab. A finding measured against it has no environment, so
  every finding now also names the solution it was measured for
  (`github_repository_drift.project_id`), which is what the automatic run reads, and the
  pull request says the version was set on the solution.
- **app.json** is the oldest `application` the repository's manifests ask for. A scan now
  stores it for every repository it reads, behind or not, in `github_repository_checks`
  (one row per repository, replaced like the findings). A warning icon marks a repository
  with findings, its tooltip saying what would move; an update pull request already
  recorded for the version (`github_update_pull_requests`, not superseded) is linked in its
  place, so a repository already in review does not keep warning.
- **Actions.** The row menu has "Create app.json pull request" (the existing
  `OpenUpdatePullRequestsAsync` for that one repository), "Create workspace files pull
  request" (below), "Check again" (the drift service's `CheckRepositoryAsync`, which re-reads
  one repository and replaces only its findings and check, then the workspace files check),
  "Open repository" and "Open solution". The page has a bulk "Create N app.json pull
  requests" over the rows shown that have none open yet, and "Check all again" (the
  organisation-wide drift scan, then every repository's workspace files) in a freshness
  strip that says when GitHub was last read. The GitHub actions show only when the
  organisation allows GitHub and the viewer has linked their account. "Updates available"
  counts a row behind on either column.
- **The page keeps up by itself.** While it is open it reads the whole list again every
  15 seconds (the database only, never GitHub), so a pull request merged on GitHub drops
  off its row once the webhook has recorded it, without a reload. While a listed build is
  queued or running, the Last build column is also read every 5 seconds (#1939). A read is
  skipped, and its result thrown away, while one of the page's own actions is running;
  that action reloads the list when it finishes.

#### Workspace files

The column says whether a repository still has the files the workbench manages, as the
organisation has them now. `RepositoryFilesService` owns it.

- **What is compared.** The repository standards, verbatim. And, when the repository
  carries `workspace.aldt.toml` naming a template that still exists, the always-included
  files that template opts into **that have no placeholders and sit at the workspace root**
  (the `.gitignore`, the ruleset), plus the `settings` of its `.code-workspace`. A file with
  placeholders - the README stub, each extension's app.json - is a starting point the team
  is expected to edit, so it is never compared; flagging it would put a warning on every
  row. A standard at the same path as an always-included file wins, as it does when the
  workbench creates a repository. Maintainer's call, 2026-11-05.
- **What the generator would write is read out of its archive**, built from the saved
  settings with no optional extensions, modules or examples, so the column cannot come to
  disagree with what New Workspace produces. Line endings and trailing blank lines are not a
  difference.
- **Workspace settings are merged, not replaced.** Every value the organisation sets must be
  present (nested objects compared key by key); settings the repository added itself are
  kept. The pull request writes the merged file, which drops comments; its body says so. A
  `.code-workspace` that does not parse, or is not there, is left alone.
- **Stored** in `github_repository_file_checks`, one row per repository with the missing and
  changed paths and the workspace files pull request open when it was read. Replaced per
  repository by "Check again", and for the organisation by "Check all again" and by the
  nightly pass of `DependencyDriftScheduler`. When an always-included file, a template or a standard was saved
  after the oldest stored check, the Repositories page says so above "Check all again",
  so a newly added file does not go unnoticed.
- **A workbench pull request that merges or closes is followed up from the webhook
  (#1942).** When the `pull_request` `closed` delivery (merged or not) names a pull request
  the workbench recorded - the workspace files one on this row, or an update pull request
  in `github_update_pull_requests` - the worker marks it closed and reads the repository
  again as Check again would, both the workspace files and the app.json drift, under the
  organisation that connected the installation and with no person in scope. If a check of
  that organisation is already running, the read waits for it, because that check may have
  read the repository before the close and would write the open pull request back - but not
  in the webhook worker, which has every other delivery behind it: the repository is parked
  in memory and `DependencyDriftScheduler` reads it on its first five-minute poll that finds
  the check finished. A restart drops what is parked; the nightly pass reads it anyway. Any
  other pull request is left to the nightly pass.
- **The pull request** is opened with the person's own account on `aldt/workspace-files`,
  added to while open, and started again from the default branch once merged or closed. A
  branch of that name with no pull request open is stepped past to `-2`, `-3`..., and when
  the workbench merges its own pull request it deletes the branch, so the next one starts on
  the plain name again. It
  writes only the files that differ.
- **Opened on their own, per solution.** The solution's "Automatic pull requests" section
  (on its Repositories tab, beside the update pull requests of #1104) has a second box,
  "Open a pull request when a repository's workspace files are out of date"
  (`oe_projects.auto_workspace_files_pull_requests`, off by default). Per solution rather
  than per organisation because the pull request is written on a person's standing, and a
  solution is where that person and the pause already live: both kinds share
  `auto_update_pull_requests_by_user_id` and `auto_update_pull_requests_blocked`, so
  whoever last turned either on (or added a repository while either is on) is the person
  for both, Resume takes over both, and turning one off keeps the person for the other.
  The nightly pass, after its workspace files check, writes the same pull request as the
  button for each of the solution's GitHub repositories the check found missing or
  different files in, paced and stopped by a rate limit like the update pull requests.
  The pace and the stop are per organisation, since every one of its solutions now writes
  with the one installation token (#1990).
- **Each proposal is offered once per repository.** Every workspace files pull request the
  workbench opens or adds to, by hand or not, is recorded in `github_workspace_files_offers`
  with a fingerprint of what it proposed: every file the organisation expects in the
  repository, with the content it wants there (and the settings file of a template
  change). What the repository has is left out, so fixing or editing one of its files by
  hand does not make a closed proposal new. The automatic run skips a fingerprint that has
  a row, open or closed, so a pull request somebody closed stays closed until the
  organisation changes those files; the button is unaffected. When there is nothing to
  write (the open pull request already carries everything, or what differs is a file the
  pull request never writes, such as a missing workspace settings file), that is recorded
  too, so later nights stop reading the repository for it.
- **No person reviews the commit before it is pushed.** With the automatic option on, a
  change an admin makes to the organisation's files (a standard, a template's
  always-included file, including a workflow under `.github/workflows/`) reaches every
  repository of the solution as a pull request under the stored person's account the same
  day, and with "Merge the workbench's pull requests automatically" on for workspace file
  updates, is merged once its build passes. The person turned that on; the pull request is
  still a normal one the repository's rules apply to.
- **Changing a repository's template** ("Change template" in the row's menu, #1913) goes
  through the same pull request: it rewrites only the `template = "..."` line of the
  `[workspace]` table in `workspace.aldt.toml` (comments and unknown keys survive) and
  writes what the new template's files differ by. Only a live, non-deprecated template of
  the organisation, and only a workspace settings file; a repository with none, or one made
  for a single extension, is told so. The check follows the new template once merged. A
  template keeps its own version of a shared file per `runtime_template_included_files.content_override`.
- **The Template column and the bulk change.** Each check also records the template the
  default branch's `workspace.aldt.toml` names (`github_repository_file_checks.template_key`),
  so the list shows it by name, falls back to the key for a template the organisation no
  longer has, and lets the search match it. Ticking rows (one per GitHub repository) and
  choosing "Change template" moves them all onto one template: the same per-repository
  change, run in turn, each row reporting its own outcome, so one refusal does not stop
  the rest.
- **A refusal says what GitHub said.** GitHub refuses a commit that adds or changes a file
  under `.github/workflows/` unless the GitHub App may write workflow files, and the
  default standards include one (`refresh-test.yml`), so that refusal names the files and
  the permission (granted on the app, then accepted by an organisation owner). Any other
  403 or 404 asks the person to check their own and the app's access to the repository, and
  other 4xx answers show GitHub's message. Only a 5xx still reads as "could not reach GitHub".

#### Renaming a repository

"Rename repository" on a row's menu, for an Editor or Admin who may manage the solution
(`RepositoryRenameService`). Asked by the maintainer, 2026-12-30, for repositories migrated
under the wrong name.

- **Renamed on GitHub with the person's own account.** GitHub asks for admin rights on the
  repository; a refusal says so, and a name already taken says that. GitHub keeps the old
  name redirecting, so clones and links elsewhere keep working.
- **The row is kept, not replaced.** Its address takes the new name, so its pipelines,
  builds and branch history stay attached. Changing the address on the solution's
  Repositories tab would remove the row and add a new one instead.
- **What is stored by `owner/name` moves with it**: the last check and its findings, the
  workspace files check, the update pull requests, the translation files already read, the
  organisation's repository list (else it would show as on no solution) and template
  modules copied from it.
  Anything already stored under the new name is dropped first, since it belongs to a
  repository that had the name before.
- **A repository stays on one solution (#1200).** A name another solution already has is
  refused before GitHub is asked.
- **A display name that only repeated the old name follows the new one**, here and when an
  address is edited on the solution's Repositories tab, so the shared extensions table and
  the solution do not keep showing the old name.
- **A rename already made on GitHub is caught up with the same way.** The old name answers
  with a redirect to the repository; when it already has the name asked for, nothing is sent
  to GitHub and only the records here move. Renames made on GitHub are not yet noticed on
  their own.
- Not offered through MCP: it changes a repository's settings on GitHub, and nothing an
  agent reads depends on it.

### When the person behind an automation leaves (#1990)

Three things run on their own on a named person's standing: a solution's automatic pull
requests (`auto_update_pull_requests_by_user_id`) and a pipeline's builds on new commits
and nightly preview check (`build_on_push_by_user_id`, `preview_check_by_user_id`). Each
used to pause by itself, on its own page, when its next run found the person gone, so one
colleague leaving meant finding and resuming every solution and pipeline one at a time
(R9 in the 2027-01-02 review). Decided by Mads on 2027-01-02: a person who left is **one
event for the organisation**.

- **What counts as leaving.** A run finds that GitHub says the person can no longer reach
  any of the repositories it needs (the "no access" pause of "the same writes when nobody
  is at the keyboard"), or an Admin disables their account
  (`UserAdministrationService.DisableUserAsync`). Losing one repository of several is not
  leaving: that repository is skipped and named, as before. Nor is an unlinked GitHub
  account, a person who can no longer manage one solution, or a night GitHub did not
  answer.
- **What GitHub says no to pauses together** (`AutomationPauseService`), with one reason
  that names them: "Anna Berg no longer has access on GitHub." or "Anna Berg is no longer
  active in AL Workbench." It is stored in the same three `*_blocked` columns, so the
  solution's Repositories tab and the pipeline page show it with their existing Resume
  buttons, and no schema changed.
- **Each other automation is asked about first.** Losing one customer's repositories is
  not losing them all, and automatic pull requests need write access where a build needs
  read. So before another automation is paused for lost GitHub access, GitHub is asked
  about that solution's repositories (`AutomationReach.TryAskAsync`, part 1's
  `TryGetLinkedPermissionAsync`) at the level that automation needs. It is paused only on
  a definite no: pull requests when the person can write to none of them, builds when they
  can read none. No answer (GitHub unreachable, no linked account, App not installed)
  leaves it alone for its own run to decide. A disabled account is a no everywhere, so
  nothing is asked. A disabled pipeline runs nothing and is never paused, as the lists
  leave it out. GitHub is asked before anything is locked.
- **Once per event.** Every later run finds the same thing and calls the same service.
  Only a run whose own automation was not already paused for this person and this cause is
  an event; the rest write nothing and tell nobody. The key is who the automation runs for
  (`*_by_user_id`) and which of the two sentences it carries (its ending), never the name
  in it, so renaming the person tells nobody twice. One person's pause is serialised on
  that person's row (an update that changes nothing, inside the transaction; no raw SQL),
  so a push and the nightly pass that notice together make one event. Solutions GitHub
  gave no answer about at the time can pause later, on their own runs, as an event of
  their own that lists only them.
- **Nobody told, nothing paused.** The notice is sent before the pause commits. When it
  reaches nobody (delivery fails, or nothing could be stored for anyone due it) the pause
  is rolled back and the run stores its own reason as before, so the next run finds the
  departure again and tries again. The other way round, a notice sent and a commit that
  then fails, tells the Admins twice; that is the cheaper mistake.
- **A pause still clears itself.** An automation the person can run again clears its
  pause on its next run, as any pause does.
- **Enabling the account again** (`UserAdministrationService.EnableUserAsync`) clears the
  "is no longer active in AL Workbench" pause from everything that person turned on. A
  pause with any other reason stays.
- **The Admins hear once** (`AutomationPauseNotifier`, category Paused automation; see
  `notifications.md`): one notification listing the solutions that were in fact paused,
  linking to the Repositories list on its Paused tab (`/repositories?show=paused`).
- **The Repositories list** marks a row whose solution has anything paused with "Paused"
  and the reason in words (automatic pull requests, automatic builds, or both), and has a
  **Paused** tab beside Updates available. The Pipelines list shows "Builds on new commits
  paused — see why" on a pipeline, the way it already showed a paused preview check.
- **Take over** is where the Admin lands: a button on each paused row, "Take over all (N)"
  beside the Paused tab for everything shown, and the bulk bar for a selection (Editors
  and above select). All are outline buttons. Someone with no GitHub account connected
  sees the button switched off with "Connect your GitHub account to take over paused
  automation", linking to Account → Repository access; someone who does not manage the
  solution sees "Ask someone who manages this solution to take it over." instead (the
  service checks both again). For each solution, `AutomationTakeoverService` asks GitHub,
  with the installation's token, what the person pressing it may do in the solution's
  repositories, and makes them the person behind what is paused there: automatic pull
  requests need write access to at least one repository, automatic builds read access to
  at least one, the runs' own rule. A solution they cannot reach stays paused and its rows
  say why and what to do, naming the repositories; a repository they cannot reach on a
  solution they otherwise can is named on its row. An answer GitHub did not give, or no
  GitHub account connected, refuses. Only what is paused is taken over; an automation that
  is running keeps its person. Each write names "still paused" itself (a conditional
  update, no raw SQL), so of two people pressing at once the second changes nothing and is
  told nothing is paused. A
  repository the App does not cover, or that nobody has confirmed, is not asked about: the
  runs use the person's own credentials there, so it counts as one they can reach.
- **Resume asks the same question** (`AutomationReach`, shared with Take over). Resume on
  the solution's Repositories tab needs write access to at least one repository, Resume on
  a pipeline's builds on new commits or preview check needs read access, and each refuses
  with the reason and what to do about it ("Not resumed: you cannot open cronus-dk/coffee
  on GitHub. Ask for access on GitHub, or have a colleague who has it resume this.") instead of
  putting someone behind an automation its next run would pause again.
- **An uninstalled or suspended GitHub App is not a person leaving.** It stops everybody's
  automations at once, so it keeps its own reason, pauses nobody else's work and tells the
  Admins nothing through this route. The Repositories list shows that reason on the row
  and under Paused, but does not offer Take over for it, and Take over and Resume both
  refuse with it: the fix is an Admin connecting GitHub again.
- **Left out.** Rows of repositories that are not on GitHub cannot be selected, so a
  paused preview check on an Azure DevOps solution is resumed on its pipeline page.
  Deploy without approval (`deploy_without_approval_by_user_id`) uses no GitHub
  credential and is not part of this. A person whose account is deleted rather than
  disabled leaves the generic "no longer has an active account" reason, since no name is
  left to show.

## #633 MCP parity for the GitHub workflows

**Decisions**

- `list_repositories` wraps `GitHubRepositoryService.ListAccessibleAsync` and reports the
  readiness reason when the list is empty for a fixable reason ("link your GitHub
  account"), so an agent can tell the person what to do.
- `create_repository` and `add_extension_to_repository` are the standalone twins of the
  options on `generate_workspace` / `generate_extension`: same plan input, same service
  call, same result shape. They exist so an agent can find them by name; the options
  stay.
- `list_translation_files(repository)` and `open_translation_pr(repository, path,
  targetLanguage, edits[], summary)` cover the Translator. The agent supplies per-unit
  edits, applied with `XliffTargetWriter.ApplyEdits` against the file the tool has just
  read, so every other byte is unchanged and the SHA the write quotes is the one it read.
- `apply_recipe` ships with #626.
- Every tool acts as the calling user, describes what it will create on GitHub before it
  does it, and is in `McpToolCatalog`.

**As built**

- **One new tool class, `Services/Mcp/Tools/GitHubTools.cs`**, holding all five tools and
  no `AppDbContext` of its own. It depends on exactly the four services the pages use -
  `GitHubRepositoryService`, `GitHubWorkspaceRepositoryService`,
  `GitHubExtensionDeliveryService`, `GitHubTranslationService` - so every repository name
  an agent supplies is resolved by `ResolveAsync` and nothing can be reached that the
  picker would not have offered. Registered in `Startup/McpRegistration.cs`; the tools sit
  in a new **GitHub repositories** group in `McpToolCatalog`, because five tools about
  repositories read badly split between "generation" and "Translator".
- **`list_repositories` answers even when there is nothing to list.** It returns the
  readiness state by name (`NotConfigured`, `NotConnected`, `NotLinked`,
  `LinkNeedsRepair`, `Ready`) so an agent can branch on it, plus one plain sentence of
  guidance - the same four sentences the pages give - and `null` guidance when everything
  is in place. Answering "why not" costs no GitHub call, so this is still useful while
  GitHub is down.
- **`create_repository` takes a name, never an owner**, exactly like the option on
  `generate_workspace`: the organisation is the connected one and there is nothing for an
  agent to re-aim. Both routes now project their result through
  `RepositoryCreationResult.From` / `RepositoryDeliveryResult.From` in the DTO file, so
  the shapes cannot drift apart. Neither standalone tool carries the ZIP - an agent that
  wants the bytes too calls `generate_workspace` / `generate_extension` with the option,
  and the descriptions say so.
- **`open_translation_pr` reads before it writes, and validates against what it read.**
  The file is opened through `GitHubTranslationService.OpenAsync`, parsed with
  `AlXliffParser`, and any edit naming a trans-unit id the file does not carry is refused
  with the ids listed and nothing committed - an edit that silently does nothing is worse
  than a refusal. An empty `edits` list is refused before GitHub is asked anything.
  `XliffTargetWriter.ApplyEdits` then writes only those targets, and the sha quoted on the
  write is the one that came back from the read.
- **The `.g.xlf` rule mirrors the Translator page.** Reading the compiler's generated file
  writes a new language file beside it (`App.g.xlf` -> `App.da-DK.xlf`) with no base sha,
  which is what makes the save refuse to flatten a translation that is already there;
  reading an ordinary translation file writes that file back, quoting its sha.
  `SetTargetLanguage` is applied when the file came from the generated source or when the
  file's declared target language is not the one being translated into - never on an
  ordinary save of a file that already names its language, so the byte-fidelity contract
  holds.
- **A conflict is reported as itself.** `GitHubContentConflictException` becomes an
  `McpException` saying the file changed since it was read and telling the agent to read
  it again and re-apply, rather than a generic GitHub failure. The other three refusals
  keep the wording the other tools use: `PlanValidationException` as
  "Validation failed: ...", `GitHubApiException` as "GitHub refused the request: ...", and
  the not-configured one passed through.
- **The pull request body's summary is optional.** Left out, the tool writes a count of
  what it changed, so a pull request opened by an assistant still says what happened.
- No migration, no new service, no new GitHub REST call: every route these tools use was
  already there for the pages.

## UX pass over the phase 2 pages

A fresh-eyes review of the pages phase 2 added or changed, applied as one pass. It
changed wording and affordances only - no new tables, columns, endpoints or agent
surfaces.

**As built**

- **Release dialog.** A release-sourced pipeline whose repository has no release with an
  `.app` attached now says so and names the repository, instead of an empty picker with a
  disabled button. The repository name is optional throughout: with none, the "downloaded
  from ..." clause is dropped rather than saying "the repository". GitHub's refusals are
  worded as something to check ("the app is still installed for {repo}").
- **Publishing field.** `GitHubReleaseService.DescribeRepositoryOptionsAsync` is the
  richer read behind `ListRepositoryOptionsAsync` (which now delegates to it): it also
  reports whether the deployment has a GitHub App and whether the solution names any
  GitHub repository. That is what lets the pipeline editor tell a solution on GitHub whose
  organisation has not connected ("an admin can connect it under Administration →
  Repositories") apart from an organisation with no GitHub at all, which still sees
  nothing. A load failure is its own message.
- **Repository standards.** Save is the page's one primary action, as on the other admin
  forms; it is blocked, with a note, while the editor still holds a file nobody has put on
  the list. Edit focuses the path box and marks the row. File order controls nothing - the
  files go into one tree at unique paths - so Move up/down went away rather than acquiring
  a caption. The summary reads "your branch rules" so it fits "Every new repository gets
  ...".
- **Untracked repositories.** The vocabulary is solutions, not tracking: "N AL
  repositories have no solution yet", "Create a solution", "Hide". Hiding is undoable for
  the session through the new `RepositoryDiscoveryService.UnignoreAsync(fullName)`, named
  by repository because that is what the panel still holds once the row has gone.
- **Recipes.** The dialog is "Use this recipe" and both ways out sit in one footer row,
  with Download still the only primary; Enter follows whichever one is set up. The admin
  page asks before opening a pull request in every repository at once, and disables the
  buttons (rather than captioning them) while the form is dirty.
- **Translation memory.** The empty state is split: a memory nobody has filled offers the
  ways to fill it, a search that matched nothing offers Clear filters.

## Fences

- **Tenant isolation.** Every new table and column is per-org or per-user. No new
  `IgnoreQueryFilters()` call site; see "What phase 2 changes" above for the one ask.
- **Secrets.** One new key-ring-encrypted secret (the webhook secret), redacted in audit.
- **No new external dependency.** Releases, check runs, rulesets and webhooks are all
  hand-rolled REST on `HttpClient`, and the HMAC is `System.Security.Cryptography`.
- **Background work stays in-process** on the existing worker bases.
- **Network.** `api.github.com`, `github.com` and now `uploads.github.com` and
  `objects.githubusercontent.com` (Release assets) outbound; one inbound route.

## Out of scope

Retro-fitting standards onto existing repositories, auto-creating solutions without a
click, three-way merges of recipe files, multi-file translation batches, editing an
existing extension in a repository, and any MCP surface for the webhook flow.

Open item, deliberately not solved here: **pull-request builds are never pruned.** Every
push to an open pull request leaves a Release and an `OeProjectBuild` row behind, so a busy
repository accumulates them indefinitely; retention for those rows wants a policy an admin
can see and set, which is its own piece of work rather than a number picked here.

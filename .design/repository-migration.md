# Migrate repositories

Moving a customer's Azure DevOps repositories into one new GitHub repository, laid out by a
workspace template (#1698). Built in three parts: #1699 (list, clone, preview), #1700
(assemble the workspace, normalise `app.json`), #1701 (create the repository, solution and
pipelines, and keep a history).

## Decisions (Mads, 2026-11-03)

- An org **Admin** tool, under Administration → Repositories → Migrate repositories. It runs
  once per customer, for more than a hundred customers over time.
- The source is one Azure DevOps project. Any mix of single-extension repositories and
  workspaces holding several extensions can be chosen. Repositories that depend on each other
  move together.
- Only each repository's default branch is copied (`main`, or `master` in repositories older
  than Azure DevOps's switch to `main`), as one new commit with no history. The new GitHub
  repository's default branch is the template's, whatever the source's was called. Nothing in Azure DevOps is
  changed, unless the Admin turns on locking the moved repositories afterwards (#1829, Mads
  2026-12-08, below). Pipelines, variable groups and secrets stay behind. No Git LFS.
- The template's workspace files win (`.code-workspace`, `.gitignore`, README, ruleset,
  `workspace.aldt.toml`). Files that the new `.gitignore` ignores are left behind.
- Each extension keeps its source folder name. An extension at a repository's root takes the
  repository's name. The Admin can rename any of them on the preview (#1830, Mads 2026-12-08,
  below).
- `app.json` is normalised to the template, but keeps `id`, `name`, `publisher`, `version`,
  `idRanges` and `dependencies`. `application`, `platform` and `runtime` are never the
  template's: they follow the customer's production environment when the solution already
  knows it, and stay as they are otherwise (Mads, 2026-11-04).
- The template's own extensions are added only when the Admin asks for them.
- The run adds the repository to the customer's existing solution when that solution has no
  GitHub repository yet (most customers were set up before their code moved; Mads, 2026-11-04),
  creates a new solution when there is none, and refuses a solution that already has one.
- The Admin's own Azure DevOps token is used, the one stored under Account → Repository access.

## Part 1: preview (#1699)

`Services/Migration/`:

- `AzureDevOpsProject` parses the address an Admin pastes (`dev.azure.com/{org}/{project}`,
  `{org}.visualstudio.com/{project}`, or `org/project`). Every call and clone goes to
  `dev.azure.com`, whatever was pasted, so the address picks a path, never a host.
- `AzureDevOpsClient` lists a project's repositories with the Admin's token. The clone address
  is built from the project and the repository name, never taken from the answer, so the token
  only ever goes to `dev.azure.com` (and, for locking, to its identity host `vssps.dev.azure.com`). Redirects are off: a refused token comes back as a redirect
  to the sign-in page (or a 203), which the client reports as a refused token.
- `RepositoryMigrationService.StartPreviewAsync` lists the project again and keeps only the ids
  the page sent that Azure DevOps really lists there, so a page cannot ask for an arbitrary
  address to be cloned with the Admin's token.
- `RepositoryMigrationQueue` (a `JobQueue`) holds each preview's state in memory, as the
  off-site restore jobs do: a preview is a throwaway reading, so a restart simply loses it.
  One running preview per person and at most eight across the server. A preview is only shown
  to the person who started it, in the organisation they started it in. Finished previews stay
  for two hours.
- `RepositoryMigrationWorker` (a `QueueDrainWorker`) runs one preview at a time under the
  Admin's identity, so the token lookup finds their token.
- `RepositoryMigrationPreviewer` asks for the repository's default branch first (`git ls-remote`),
  so an empty repository or a default branch that is gone is its own answer. It then makes a shallow, blobless clone and a sparse checkout of everything
  except `.alpackages/` at any depth. Old versions of files are never fetched, which is what
  keeps the multi-gigabyte repositories (years of committed `.alpackages`) quick. The clones are
  deleted when the preview ends.
- `MigrationSourceAnalyzer` reads the clones. Every folder with an `app.json` outside tooling
  folders is an extension, test apps included. It blocks on: an unreadable `app.json` or one
  without an id, two extensions with the same id, two extensions that would share a folder, and
  a file over 100 MB (GitHub's limit) outside `.alpackages`. It warns about a repository with no
  extension, and about a dependency on an app by the same publisher that is not in the run,
  which usually means a repository was left unticked.

Nothing is written to GitHub or the database in parts 1 and 2.

## Part 2: the templated workspace (#1700)

The page gains step 3, "New repository": the customer's name (it names the solution and the
workspace, as on New Workspace), an optional short name, the template, and "Also add the
template's own extensions" (off). `RepositoryMigrationService` turns these into a `ProjectPlan`
at request time: the template's own id range and application version, no examples, the
customer's tenant id when a solution of their name knows it (its Business Central connection,
else its environments; blank otherwise, never made up, Mads 2026-11-05), and the template's default modules only when its extensions are wanted. The plan is
validated the way New Workspace validates it, so a bad template or name is refused before
anything is cloned. The plan rides on the job.

Once the sources are sound (`MigrationSourceAnalysis.CanMigrate`), the previewer hands the clones
to `MigrationWorkspaceBuilder`, which writes the workspace into the preview's temporary folder:

- **The template, generated as New Workspace generates it.** `GenerationService` builds the ZIP;
  the builder unpacks it and drops the template's extension folders unless they were asked for.
- **A template extension the customer already has is skipped (#1826).** When the template's own
  extensions are asked for, one is left out, with a warning, when a moved extension has its
  folder (the source's own folder name, not one typed on the preview), its app id, or its name
  and publisher. The kept template extensions that depend on it are pointed at the moved one,
  and a module it came from is dropped from `workspace.aldt.toml`. A template extension with no
  id is never skipped this way. A moved folder that lands on a kept template extension's folder,
  or on any other name the template uses at the root (README, `.code-workspace`, `ARCHIVE.md`),
  blocks and asks for a rename.
- **Each extension in its folder.** Copied without links, `.git`, `.alpackages`, or the folders
  of extensions nested inside it (a test app inside its app's folder gets a folder of its own).
  An extension at a repository's root also leaves behind that repository's own `.gitignore`,
  `.code-workspace`, `azure-pipelines*.yml`, `.azuredevops/`, `.pipelines/` and `.github/`.
- **Everything else in a source stays behind and is listed:** files outside every extension, as
  whole folders where nothing inside moves. A source file the template has its own of (README,
  `.code-workspace`) is listed as replaced.
- **`app.json` rebuilt on the template's** (`MigrationAppJson`): the template's first extension's
  `app.json`, as generated, is the base. Always the source's, and removed when the source has
  none: `id`, `name`, `publisher`, `version`, `idRanges`/`idRange`, `dependencies`. The source's
  when it has a value, otherwise the template's: `brief`, `description`, `logo` (only when the
  file it names came along; a logo kept beside the extensions in the old repository is left behind,
  so the template's, re-aimed at the workspace's own asset, takes its place), `screenshots`,
  `supportedLocales`, `target`, `internalsVisibleTo`, `propagateDependencies`,
  `preprocessorSymbols`, `resourceFolders`, `applicationInsightsConnectionString`,
  `applicationInsightsKey`, `keyVaultUrls`. `application`, `platform` and `runtime`: when a
  solution of the customer's name has a production environment, any of them on a different
  major version from production's (the lowest, if there are several) is set to that wave's first
  release (`26.0.0.0`, runtime `15.0`), and one on the same major is left alone; with no
  production version they stay the source's, and the template's is used only where the source
  has none. `features` is the union. Everything else is the template's, and a setting only the
  source has is removed. The result is laid out like the template's `app.json`: every property
  sits where the template puts it, spelled as the template spells it, and kept settings the
  template lacks follow (Mads, so sources written over the years end up reading alike).
  The extra kept settings beyond Mads's list describe or configure one app (an on-premises target, a telemetry key, a test app's `internalsVisibleTo`); overwriting
  them would break the app rather than tidy it.
- **The workspace files** point at the moved folders: the template's `.code-workspace` lists them
  instead of its own extension folders, and `workspace.aldt.toml` records each moved extension
  with kind `migrated`, its id, range, source repository and folder, and the commit read.
- **`ARCHIVE.md` at the root** (Mads): the date of the move, a link to the Azure DevOps project,
  and a table linking each source repository and the commit copied from it, since the history
  itself stays behind.
- **The template's `.gitignore` decides the rest.** The builder runs `git init` and
  `git ls-files --others --ignored --exclude-standard --directory` in the folder, removes what
  git ignores inside the moved extensions and lists it, then removes the `.git` folder again.
  Asking git means the preview and the later push agree exactly. When the `.gitignore` ignores
  an extension's whole folder by its name (a folder called `CRONUS.app`), that blocks and asks
  for a rename rather than dropping the extension.

**Renaming a folder on the preview (#1830).** Each moved extension's folder name in the preview
table is a button; the Admin types a new name and the same repositories are previewed again with
it, since the folder name feeds every check. Names are kept per source (`repository` or
`repository/path`), so they survive a re-preview. A name is one plain folder: letters, ASCII
digits, spaces, `.`, `_` and `-`, starting with a letter or digit, not ending in `.`, not a
Windows reserved name, at most `MaxFolderLength` characters; the input mirrors the server's
rule. A blank name gives the folder its own name back, and clearing one never renamed does
nothing. The run refuses with "Preview again" when a previewed repository was renamed in Azure
DevOps since the preview, since the folder names and the commit check go by repository name.

The preview shows the template's root files, each extension's `app.json` changes (settings
that only gain an empty value from the template are summarised in one line), and the list of
what stays behind. The folder is deleted with the clones; part 3 builds it again and pushes it.

## Part 3: create the repository (#1701)

A ready preview (nothing blocking in the sources or the workspace) gets step 5, "Create the
repository": the repository name (suggested from the customer's name in the organisation's
repository style), private (on), and "Set up build pipelines" (on). "Create repository" is
then the page's primary action; the preview button turns outline.

`RepositoryMigrationService.StartMigrationAsync` takes the preview's id, never the page's copy of
it. It takes the target the preview laid out, lists the repositories from Azure
DevOps again, and checks on the request everything that would refuse the creation before
anything exists: the name, GitHub's readiness and the Admin's membership
(`GitHubWorkspaceRepositoryService.CheckCanCreateAsync`, shared with New Workspace), and a
solution of the same name. It then queues a **migration run**: the same job on the same queue,
carrying a `MigrationCreateRequest` with the commit of the default branch the preview read in each
repository, keyed by Azure DevOps repository id. The page shows the run in place of the
preview, with a stage line. A preview starts at most one run; a second tab is told it was used.

The template is pinned too (#1706): the preview generates it once and keeps the generated files
on the in-memory preview, with the rest of the target (customer, short name, tenant, production
version), and the run lays out exactly those. An edit to the template, or its deletion, between
the preview and the run is not picked up; preview again to use the new one. The repositories
cannot be kept the same way, which is why each default branch is checked instead.

The run clones again, and stops with "The default branch has changed ... preview again" if any
repository's default branch moved since the preview (or a repository the preview did not read is in the run), so
what is pushed is what the Admin looked at. It builds the
workspace again and hands it to `RepositoryMigrationPublisher`, which:

- creates the repository through `GitHubWorkspaceRepositoryService.CreateAndFillAsync`, the same
  sequence New Workspace runs (repository, standard files, branches, branch rules, solution,
  pipelines), with a different fill;
- **fills it with one git push**, not the Contents API: the organisation's standard files are
  laid over the workspace, everything left is added with `git add --force` (the preview already
  removed what the template's `.gitignore` leaves out, and a standard `.gitignore` must not
  silently drop files the preview listed), then one commit (author: the GitHub App's bot account, `{slug}[bot]`, with the Admin's linked
  GitHub account as `Co-authored-by`, since a migration is a machine copy of others' code; the
  Admin's account when the bot cannot be looked up; Mads 2026-12-21; message:
  the Azure DevOps project, each repository and the commit read, and the template) is pushed to
  the default branch on the installation token. A customer's source is thousands of files, and
  an API call each would spend the installation's hourly allowance that builds and webhooks
  share;
- records the run in `repository_migrations` (who, when, from where, which repositories by
  Azure DevOps id and which commits, the customer, short name, template and whether its own
  extensions were asked for, into which repository, by name and by GitHub's number, and solution,
  and the outcome), whatever the outcome: created, refused, failed
  after the repository was made (the row names it), or stopped before GitHub because a default branch
  moved or the sources no longer move cleanly.

A push that fails leaves an empty repository behind; the refusal says so and says to delete it
and run again. A push the organisation's branch rules refuse says which setting an owner has to
change first. Nothing else is undone automatically.

**Locking the Azure DevOps repositories (#1829).** Step 5 offers "Lock the Azure DevOps
repositories" (off) and, under it, "Also rename them to end in -ARCHIVED" (off): what Admins
did by hand with a PowerShell script after each move. `AzureDevOpsRepositoryLocker` denies
49404 (Contribute, Force push, Create branch, Create tag, Manage notes, both Bypass policies,
Contribute to pull requests) on the Git Repositories namespace, token
`repoV2/{projectId}/{repoId}`, to every group in the project (from the graph API, teams
included) and every Build Service identity (domain "Build", or "Build Service" in its display
name; its principal name is a GUID), merged with what they already have. Organisation-level
groups such as Project Collection Administrators, and people given rights on the repository one
by one, are not denied, as with the script; the switch's hint says "the project's members and
pipelines" for that reason. Read is untouched, and Manage permissions is deliberately not denied, so the
lock can be undone in Azure DevOps by anyone who can manage the repository's security.

- **Checked up front, changing nothing:** when the switch is turned on (and when rename or a
  companion is toggled), and again in `StartMigrationAsync`, for the repositories the run would
  lock only (see `SourcesToLock` below). It asks for the Admin's Manage permissions (and
  Rename repository) on each repository with the batch permission evaluation API in the Git Repositories namespace (`2e9eb7ed-3c0a-47d4-87c1-0ffdd275fd87`; a mistyped id answered 500, TF205045, in production, #1854), lists the groups and build
  service identities and resolves them to identity descriptors, and when renaming checks that no
  other repository already has the archived name (a moved repository that keeps its name
  counts). A refusal names the scope the token lacks (Security (Manage), Graph (Read),
  Identity (Read)) or the repositories the Admin may not manage, and Create stays disabled
  while it stands, with "Check again" beside it. The Code (Read, write & manage) scope the
  rename needs cannot be asked without renaming, so a token without it fails the rename at run
  time, as a warning that says which name to rename to by hand. Any repository that was not
  renamed, for whatever reason, gets that warning, since `ARCHIVE.md` already links the new name.
- **Runs only after the code is on GitHub,** inside `PublishAsync` after `CreateAndFillAsync`
  and after the companion repositories (#1827), before the run is recorded. Anything at all
  that goes wrong then is a warning beside the success, never a failure, and the run is still
  recorded; a repository that could not be locked is not renamed. A server stopping after the
  push skips the lock with a warning and still records the run.
- **Renaming rewrites `ARCHIVE.md`** (the main repository's and each companion's) before the
  push to link the archived names, since the old ones stop resolving.
- The history row records `sources_locked` (every moved repository was locked) and
  `sources_renamed` (also every one renamed). `RepositoryMigrationPublisher.SourcesToLock` is the one place that decides
  which repositories a run locks: every one whose code was moved, so each repository that went
  into the main repository plus each companion that was created. A repository with no extension
  that was left behind, or whose companion failed, stays open.

**Running again.** Deleting the GitHub repository and the solution's pipelines is enough to run a
customer again, except that the solution keeps its name. So when a solution of the customer's
name exists, the page offers **"Replace the existing solution"** only if a successful earlier
migration created that solution and GitHub says its repository is gone (asked with the
installation token, which can see every repository the app created, and only for a repository in
the GitHub organisation connected now: one elsewhere is out of sight, not gone). It is asked by
GitHub's number for the repository, so a renamed repository is not taken for a deleted one; runs
recorded before the number was kept (#1706) are asked by name. After a
confirmation, the old solution and its pipelines are soft-deleted once the new repository holds
the code and before the new solution is registered, so a run refused earlier (the name is taken,
the push failed) leaves the old solution as it was.

**An existing solution.** A solution of the customer's name with no GitHub repository is joined
rather than duplicated: the new repository is registered on it, and build pipelines are added
as New Workspace adds them to a solution it is given (only when it is the solution's sole
repository). Any other solution of that name, one that already has a GitHub repository, is
refused: the Admin picks another customer name or removes that repository first.

**Step 3 checks the customer name** as it is typed (#1706), with the same lookup step 5 uses: a
solution of that name with no GitHub repository is named as the one the repository will join,
one from an earlier migration whose repository is gone is named as replaceable in step 5, and
any other is a warning that the name would be refused, while the Admin can still change it and
before a preview spends minutes cloning. It warns rather than blocks, since removing the
repository from that solution meanwhile is a valid way out.

**Earlier migrations** lists the organisation's runs, newest first, below the steps, so with a
hundred customers to move the Admin can see which are done. It shows 25 at a time with Show
more, and searches customer name, Azure DevOps project and GitHub repository (#1706). A failed
run offers **Migrate again**, which fills in steps 1 to 3 from the row: the project is listed
again, the same repositories are ticked by Azure DevOps id (all of them, as on any listing, for
a run recorded before the ids were kept), and the customer, short name, template and template
extensions are put back. Nothing starts until the Admin previews. Run state itself stays in memory
like a preview's. A restart in the middle of a run loses it without a history row, and may
leave a half-made repository on GitHub; the run's failure message says to check for one.
The page serialises its own database reads, because the poll that follows a run and a button
press can otherwise reach the shared context at the same time.

## Companion repositories (#1827)

Some customers keep non-AL code in the same Azure DevOps project, such as a small C# service
that moves data from an on-premises environment to the cloud. That code does not belong in the
templated AL repository: its build, releases and access have nothing in common with the
extensions'. So it moves into a plain repository of its own that sorts next to the customer's
(Mads, 2026-12-08).

- **Which repositories.** A chosen repository with no `app.json` anywhere (outside tooling
  folders) is a companion. One whose `app.json` cannot be read is a broken extension and still
  blocks. A non-AL folder inside an AL repository stays behind, as before.
- **The preview** lists the companions with their file count instead of listing their files as
  left behind, and they stay out of the main repository's `ARCHIVE.md` and commit message. Their
  Azure DevOps pipeline files are listed as left behind. The 100 MB rule and the "default branch has
  not moved since the preview" rule apply to them like to any source. Any source using Git
  submodules or Git LFS (from its root `.gitattributes`) gets a warning: a plain copy carries
  neither.
- **Step 5** offers each companion as "Move ... to its own repository", on by default (the Admin
  ticked it), with a name that follows the main repository's name plus the source's in kebab
  case (`abj-core` and `abj-core-ridder-sync-service`, or `abj-core-companion` when the source's
  name leaves nothing) until the Admin types one. Turned off, it
  stays in Azure DevOps. Each name must be valid, differ from the main repository's and the
  other companions', and not already exist in the GitHub organisation (a name GitHub only
  redirects to a renamed repository is free); all of that is checked on the request, before
  anything is created.
- **What a companion gets.** Created after the main repository, its solution and pipelines, with
  the same visibility: the source's default branch as it was, less `azure-pipelines*.yml`, `.azuredevops/` and
  `.pipelines/`, plus an `ARCHIVE.md` linking the source repository and commit, in one commit by
  the same author. It keeps its own `.gitignore` and anything else: no template rules apply.
  No solution, pipelines or `test` branch, and none of the organisation's repository standards:
  the standard ruleset can require AL Workbench's build check, which never runs on a repository
  without AL, so every pull request there would be blocked.
- **When it fails.** The main repository exists by then, so a companion that cannot be created or
  pushed is a warning beside the success, saying what to do by hand; the run still succeeds.
- **History.** The run's row keeps the companions it created (`companion_repositories`), and
  Earlier migrations lists them under the main repository.
- **Left out:** GitHub topics or custom properties to group a customer's repositories. The shared
  name prefix groups them on the organisation's page.

## One shared extension (#1875)

An extension several customers depend on (a connector, a profile app) moves on its own rather
than into a customer's workspace (Mads, 2026-12-22). Step 3 asks "What are you moving?": a
customer's repositories, or one shared extension. See `shared-extensions.md` for what a shared
extension is.

- **Layout.** As New Extension lays one out (`generation-engine.md`, "Standalone extension
  generation"), not as New Workspace: the extension sits at the repository's root, beside the
  template's root files (`.gitignore`, README, the ruleset under `.assets/`) and
  `workspace.aldt.toml` of kind `extension`, written from the moved `app.json` so New Extension can
  reopen it. No `.code-workspace` file and none of the template's scaffold: only root files and
  dot-folders of the generated extension are used. At the root the template's files win, as for a
  workspace; inside folders the extension's own (`src`, `.vscode`) win. `app.json` is rebuilt on
  the template's like any moved extension, with no production version to follow, since a shared
  extension runs on many customers' environments.
- **Exactly one extension.** A preview that finds none, or more than one, blocks with a finding
  saying so. Companion repositories are still offered as usual.
- **Step 3** asks for the shared extension's name, which names the solution; the extension keeps
  its own name in `app.json`. The short name, folder names and "template's own extensions" do not
  apply and are hidden. A shared extension's folder can't be renamed on the preview.
- **Solution.** A new shared extension solution, Public, as every solution "Create repository"
  makes. A solution of the same name is joined only when it is also a shared extension without a
  GitHub repository; a customer's solution of that name refuses the run, and a customer migration
  likewise never joins a shared extension.
- **History.** The run's row keeps `shared_extension`, so Migrate again refills the choice, and
  Earlier migrations marks it.

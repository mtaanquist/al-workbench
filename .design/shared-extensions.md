# Shared extensions

Status: shipped (#1868); copying into new workspaces added in #1921.

## The problem

Some extensions are used by many customers (a profiles extension, a Markdown editor, a
SharePoint connector). Each lives in its own repository and is built once, in its own solution.
Existing customer apps depend on them through a normal `app.json` dependency; a new workspace
takes a copy of the code instead (see "Offering them in New Workspace and New Extension").

## A kind of solution, not a fake customer

Builds, pipelines, versions, symbols and access all belong to a solution, so a repository needs
one to build. A plain "internal" customer solution was rejected as hacky (Mads, 2026-12-22): it
carries a customer, a Business Central connection, environments and deployment pipelines that
mean nothing for a shared extension.

So `oe_projects.kind` is either `Customer` (the default) or `SharedExtension`, chosen when the
solution is created and never changed afterwards.

- **What a shared extension has.** Repositories, build pipelines, builds, symbols, access. It
  has no Customer, Environments or Business Central tab, and opens on General.
- **What it refuses.** `ProjectConnectionService.SaveConnectionAsync` refuses a Business Central
  connection, so it never discovers environments and so can never get a deployment pipeline.
  Linking on-premises service tiers already needs an on-premises hosting, which it never has.
- **Never Private.** A build only takes a dependency from a Public or Read-only solution (see
  `object-explorer-project-builds.md`, "Resolve symbols"), so a Private shared extension would be
  one nobody could build against. The create form and the Access tab do not offer Private, and
  `ProjectService` refuses it on create and in `SetAccessAsync`.
- **Where it is created.** `/solutions/new?kind=shared` (the Repositories page's "New shared
  extension" links there), the kind choice on the create form, "Add as shared extension" on a
  repository the untracked-repositories panel lists, and Migrate Repositories' "One shared
  extension" (#1875).
- **Where it is listed.** On Repositories, not Solutions (Mads, 2026-12-22): to its users it is
  code several customers depend on, not a customer. The Repositories page lists every shared
  extension in its own section below the table, with or without a repository yet, and marks
  their repositories in the table. The Solutions list leaves them out, and so does every place
  that picks a customer: the solution picker on New Workspace and the deployment pipeline forms.
  Its own page keeps the `/solutions/{id}` address; its trail and back link go to Repositories.
  `list_solutions` carries `kind`.

## Recorded build links

A build records each app it took from another solution's build in
`oe_project_build_dependencies` (#1869; see `object-explorer-project-builds.md`, "Resolve
symbols"). That is what the delivery and the repository view read.

## Delivering shared extensions

A deployment pipeline that deploys builds has "Install the shared extensions it needs"
(`install_shared_extensions`, on by default; #1871). When a deployment is queued, every app the
build recorded taking from a shared extension's build is compared with the environment's app list
as last read. One that is missing, or installed at a lower version than the build compiled
against, is added ahead of the build's own apps, in the order the build recorded them, and
marked `is_shared_extension` on its result row with the artifact it came from
(`shared_artifact_id`). The deployment page labels those rows "Shared extension".

What it deliberately does not do:

- It never installs a newer version than the build compiled against. Moving every environment to a
  new version of a shared extension was #1874, closed in favour of copying (#1921).
- A shared row is treated like an app carried over unchanged from an earlier build: if the live
  check at run time finds the environment already has it at that version or newer, it is skipped
  rather than refused.
- It is refused under an install timing that waits for an update, for the same reason a build
  with several apps is: Business Central installs scheduled apps in no order we control.
- A shared extension whose build has been deleted since the deployment was queued fails the
  deployment with that app named, and nothing is sent, unless the environment already has it at
  that version or newer, in which case it is skipped. Its row records the app id up front so it
  can still be matched.
- Moving such a deployment to a later update is refused for the same reason as above.
- Approving a prepared deployment works its rows out again, since the environment or the setting
  may have changed since it was prepared.
- On-premises, the shared extension's objects go through the licence check with the build's own.
- An app the build took from another customer's solution is not installed: that was never part
  of delivering this solution.
- A shared extension that has been deleted or made Private since the build is not installed from
  here. When the environment still needs it, the deployment is refused, naming it.
- Deleting a shared extension names the solutions that still use it before it goes; their next
  builds fail until they stop depending on it.

## Showing who uses what

Read from the build links (#1872), always from a solution's newest successful pipeline build for
the current Business Central, which is the build a deployment would take:

- A customer's Repositories tab lists the shared extensions that build used, with the version.
  Nothing is drawn when it used none.
- A shared extension has a "Used by" tab listing the solutions the caller can see whose newest
  build used it. The command palette offers it among the shared extension's tabs (#1894).

A dependency in app.json that no solution builds shows up where it always has: the build fails
naming it.

## Offering them in New Workspace and New Extension

Both forms offer the apps of every shared extension's newest successful build (#1872).

**New Workspace copies them in** (#1921, Mads, 2026-12-31). Rolling a new shared-extension
version out to every customer was not wanted (#1874, closed), so a workspace takes a copy of the
code instead, almost as if the version were pinned, and the customer's repository can change its
copy without changing it for anyone else. Each picked app becomes its own extension folder in the
workspace, holding the files its newest build compiled, and the workspace's first extension
depends on the copy at the version its app.json gives. Only copying is offered: one way of doing
it.

- **The copy keeps the shared extension's app id** (Mads, 2026-12-31). It is that extension,
  pinned: an environment that already has it upgrades in place, and a new id would clash with
  the original on object ids and names wherever both were installed. Its object ids are kept as
  well, so generation refuses a workspace whose own ranges overlap the copy's and says to move
  them or leave the copy out.
- **Where the code comes from.** Generation never calls GitHub, so a shared extension's pipeline
  build keeps each app's folder, as committed, as a zip in `oe_project_build_artifact_sources`
  beside its `.app` (`SharedExtensionSource`). Symbol packages, compiled apps, caches, links
  and other apps' folders nested inside are left out, and a folder over 5,000 files or 50 MB
  keeps nothing, with a line in the build log. A build from before this existed kept nothing,
  so the form shows that app as needing its solution built again, and generation refuses it.
- **The folder** is named after the one the app had in its own repository, or after the app
  when it sat at the root, in a folder whose name says nothing (`App`, `src`), or in one whose
  name another extension of the workspace already has. An app at its repository's root leaves
  the repository's own set-up (`.github`, `.AL-Go`, the `.code-workspace`) behind, and any
  subfolder with an `app.json` of its own (a test app) is left out. `workspace.aldt.toml` records it with kind `shared` and the
  repository and commit it was copied from, the same record a module copied from GitHub
  carries.
- **Building and delivering the copy.** The customer's build compiles the copy like any of its
  own extensions, so it never takes that app from the shared extension's build, never records
  a link to it, and a delivery never installs the shared one in its place. The other way round,
  another solution that depends on the app is never resolved from a customer's copy, which may
  have been changed: when a shared extension builds an app, only its builds (and the solution's
  own) are candidates for it.
- **What it deliberately does not do.** The shared extension's "Used by" tab lists only
  solutions that depend on it, not ones that hold a copy. A customer pipeline that numbers its
  apps gives the copy the customer's build number, which can sort below a version of the shared
  extension an environment already has; the copy's version is the customer's to manage.

**New Extension adds a dependency.** It shows them as their own group in the dependency picker
and writes an app.json dependency at the version the picker showed, which the person can edit
there. A shared extension copied into a workspace is not pre-selected as a dependency of a new
extension added to it, and its ids don't move where the next extension's range starts.

The MCP twin is `list_shared_extensions` (with `canCopy`), plus `sharedExtensionAppIds` on
`generate_workspace`.

## Download symbols

A customer's "Shared extensions" section has Download symbols (#1873): one zip of the shared
extension packages the solution's newest successful build compiled against, at the versions it
used, to unpack into each extension's `.alpackages` folder so the code compiles locally. It is
gated like the solution itself, and a package whose build has since been deleted is left out. The
MCP twin is `get_solution_shared_symbols`, which returns a download path per app and for the zip.
Git submodules were considered and set aside: every customer build would compile and deliver its
own copy, and each repository would pin its own commit. A package feed for the AL extension's
`al.nugetFeeds` setting was also left for later, since that setting only reads feeds that need no
sign-in.

## Still to come

Nothing planned. Rolling a new version out to every environment that has it (#1874) was closed
in favour of copying (#1921).

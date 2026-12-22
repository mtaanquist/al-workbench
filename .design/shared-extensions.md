# Shared extensions

Status: in progress on `staging/shared-extensions` (#1868).

## The problem

Some extensions are used by many customers (a profiles extension, a Markdown editor, a
SharePoint connector). Each lives in its own repository. Customer apps depend on them through a
normal `app.json` dependency, not a copy of the code: a copy per customer drifts, and moving away
from that drift is the point.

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

## Showing who uses what

Read from the build links (#1872), always from a solution's newest successful pipeline build for
the current Business Central, which is the build a deployment would take:

- A customer's Repositories tab lists the shared extensions that build used, with the version.
  Nothing is drawn when it used none.
- A shared extension has a "Used by" tab listing the solutions the caller can see whose newest
  build used it.

A dependency in app.json that no solution builds shows up where it always has: the build fails
naming it.

## Offering them in New Workspace and New Extension

Both forms offer the apps of every shared extension's newest successful build (#1872). New
Extension shows them as their own group in the dependency picker; New Workspace has a "Shared
extensions" section that adds the picked ones to the first extension the template generates.
Either way only an app.json dependency at that build's version is written. A copy was considered
and set aside: it would keep the original's app id and clash with it in any environment, and
copying code into a workspace is what catalogue modules are for. Generation looks each picked app
up again rather than trusting the version the page showed. The MCP twin is
`list_shared_extensions`, plus `sharedExtensionAppIds` on `generate_workspace`.

## Still to come

Each is its own issue under #1868: a Download symbols action for local development (#1873; git
submodules were considered and set aside); rolling a new version out to every environment that has
it (#1874).

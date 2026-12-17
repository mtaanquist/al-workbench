# Usage

Who uses AL Workbench and for what, for the people who run it: an organisation's
Admins see the people in their organisation, a SiteAdmin sees one row per
organisation. Asked for in December 2026 to understand adoption, not to monitor
anyone: there is no time-on-page, no addresses, no search terms and no assistant
arguments anywhere in it.

## What is counted

| Channel | Counted when | Stored as |
|---|---|---|
| Browser (`Web`) | A signed-in GET that a Razor page answered with 200: a full load or an enhanced navigation. Not scripts, API calls, redirects or error pages. | The page's **area**: the tool whose pages live under the address (the same prefix match `ToolAccessGate` uses), else `Home`, `Account`, `Admin`, `SiteAdmin` or `Other`. |
| AI assistant (`Mcp`) | An MCP tool call that got past the tool switch (`McpToolGate`), by a name the catalogue knows. | The tool's wire name. Its arguments are never looked at. |

The counting is `Endpoints/ActivityRecording.cs` (pages) and the call filter in
`Startup/McpRegistration.cs` (assistant). Both only add one to an in-memory tally,
`ActivityBuffer`; neither queries the database.

## Storage

Two tables of daily counts, keyed by UTC day, channel and area:

- `organization_activity_days` - per organisation. **Always recorded**, whatever
  the organisation's setting, because it names nobody. Kept 25 months
  (`ActivityWriter.OrganizationRetentionDays`). It backs the SiteAdmin view and an
  organisation's own totals, and may one day inform how use is charged.
- `user_activity_days` - per person. Recorded only while the organisation has
  **Record usage per person** on (`organization_settings.record_user_activity`, off
  by default). Kept 13 months (`ActivityWriter.UserRetentionDays`), so a year can be
  compared with the one before. Deleted with the user, and all of an organisation's
  rows are deleted when the setting is switched off.

`ActivityWriter` (a `PolledScheduler`) drains the tally every 30 seconds into both
tables with one `INSERT ... ON CONFLICT DO UPDATE` each, over arrays. The per-person
insert joins `users` (the person must still belong to the organisation the use was
counted under) and `organization_settings` (the setting is read fresh on every
batch). A failed batch goes back into the tally. The tally is bounded by distinct
keys (`ActivityBuffer.MaxKeys`); past it new keys are dropped and counted. A crash
loses at most the last 30 seconds. Once a day the writer deletes rows past
retention.

There is no raw event log and no rollup of rollups: at hundreds of users the
per-person table stays in the low millions of rows over 13 months, and every page
is a `GROUP BY` over one organisation's index range.

Both tables carry the tenant query filter. They are listed with the audit tables in
`TenantTableCatalog`: counted toward an organisation's storage, left out of the
per-tenant backup and restore (a restore keeps the figures as they are).

## Pages

| Route | Who | Shows |
|---|---|---|
| `/admin/usage` | Admin | With per-person recording off: the organisation's totals and an offer to turn it on (with a confirmation that says what is and is not recorded). With it on: active people, median active days, pages and assistant calls; active people per day split browser only / both / assistant only; a table of people with the last 30 days as a strip. |
| `/admin/usage/areas` | Admin | People by area, shaded by count; pages or assistant calls (grouped as in `McpToolCatalog`). |
| `/admin/usage/people/{id}` | Admin | One person: a year of days, pages by area, assistant tools. |
| `/account/activity` | Everyone | The person's own figures, the same view their Admins see, or a line saying the organisation does not record them. |
| `/site-admin/usage`, `/site-admin/usage/areas` | SiteAdmin | The same overview and grid with one row per organisation, read from the organisation table only. |

All take `?days=7|30|90|365`; the 12-month chart is weekly. The table is sorted by
who was active last, never ranked by volume.

The SiteAdmin view is the one cross-organisation read
(`ActivityService.AllOrganizationFacts`, fence category 2, approved by the
maintainer in December 2026). It reads only `organization_activity_days`; the
per-person table is never read across organisations.

## Privacy

Per-person figures are personal data about employees. The design keeps them
proportionate: counts per day only, short retention, off until an Admin turns it on
after a confirmation that tells them to inform their colleagues, deleted when turned
off, and visible to each person under Account. Telling staff in the organisation's
own privacy information is the organisation's part, not the app's.

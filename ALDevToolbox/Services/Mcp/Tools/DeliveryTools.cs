using System.ComponentModel;
using ALDevToolbox.Domain.ValueObjects;
using ALDevToolbox.Services.GitHub;
using ALDevToolbox.Services.ObjectExplorer;
using ALDevToolbox.Services.ObjectExplorer.Delivery;
using ALDevToolbox.Services.ObjectExplorer.Projects;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace ALDevToolbox.Services.Mcp.Tools;

/// <summary>
/// MCP tools over SaaS delivery — the agent-facing parallel of the Deployments web tool.
/// A deployment pipeline (the <c>OeReleasePipeline</c> entity) is the reusable "where +
/// how" of a deploy (a build pipeline's artifacts → one Business Central environment); a
/// deployment (an <c>OeProjectDelivery</c> row) is one run of it. Agents can list
/// deployment pipelines, deploy a successful build now, and read a pipeline's deployment
/// history with per-app outcomes. Deploying runs asynchronously in the same in-process
/// worker the web "Deploy now" uses, so <c>deploy_build</c> returns a deployment id to
/// poll with <c>list_deployments</c> rather than blocking to completion.
/// Access-gating and validation come from <see cref="DeliveryService"/> itself (the
/// project owner / org Admin / an assigned team, via <c>ProjectAccess</c>); this class
/// only translates its exceptions into <see cref="McpException"/>. All reads are
/// org-scoped by the EF query filter and project-scoped by the same authority — a
/// Private project the caller has no grant on is absent from every list here and
/// unresolvable by id. Scheduling a future deployment stays a web-only surface for now,
/// and so does approving or dismissing a deployment the pipeline prepared (#934): agents
/// see it as "proposed" and nothing more. The tool names follow the product's words, not
/// the entity names; see <c>.design/saas-delivery.md</c> ("Vocabulary", "MCP parity").
/// </summary>
[McpServerToolType]
public sealed class DeliveryTools
{
    private readonly DeliveryService _deliveries;
    private readonly ReleasePipelineService _releasePipelines;
    private readonly GitHubReleaseService _githubReleases;
    private readonly ArtifactService _artifacts;

    public DeliveryTools(
        DeliveryService deliveries,
        ReleasePipelineService releasePipelines,
        GitHubReleaseService githubReleases,
        ArtifactService artifacts)
    {
        _deliveries = deliveries;
        _releasePipelines = releasePipelines;
        _githubReleases = githubReleases;
        _artifacts = artifacts;
    }

    private const int DefaultPipelineLimit = 25;

    private static bool Has(string? value, string needle) =>
        !string.IsNullOrEmpty(value) && value.Contains(needle, StringComparison.OrdinalIgnoreCase);

    [McpServerTool(Name = "list_deployment_pipelines", ReadOnly = true)]
    [Description("Lists the deployment pipelines you can see in the organisation — each is a named 'deploy this build pipeline's builds to this Business Central environment' target. The target can be a Business Central online environment or a customer's on-premises service tier, which is deployed to through the customer's gateway (targetIsOnPremises). Returns each pipeline's id, name, its owning solution (id and name), its source build pipeline (or, for a pipeline that installs a repository's GitHub releases, that repository), the target environment (name, Production/Sandbox type, and whether it is still present in Business Central), when installs run (its deployment schedule), schema sync mode, and whether a new successful build prepares a deployment for a person to approve (prepareDeploymentOnNewBuild; nothing installs until someone approves it in the web UI), and its branch rule: when restrictBranch is true it only deploys builds made from allowedBranch (null means the repositories' default branch). buildPipelineDeleted is true when its source build pipeline was deleted, so no new builds will reach it. disabled is true when the deployment pipeline is disabled (a new one starts disabled until someone enables it): deploy_build refuses it and nothing deploys through it until a person enables it in the web UI. buildPipelineDisabled is true when its source build pipeline is disabled, so no new builds will reach it, though its earlier builds can still be deployed. Deploying refuses a build from another branch, and an app older than the version the environment already has. Archived deployment pipelines (kept only for their history) and pipelines under a private solution you are not on the team for are not listed. Returns the first 25 unless you raise limit; Truncated and Note say whether more were left out, so pass search or solutionId to narrow it. Use an id with deploy_build (to deploy a build) or list_deployments (to see its history).")]
    public async Task<CappedRows<ReleasePipelineRow>> ListReleasePipelinesAsync(
        [Description("Optional solution id to list only that solution's deployment pipelines.")] int? solutionId = null,
        [Description("Optional case-insensitive substring of the deployment pipeline's name, its solution, its environment's name or type, its build pipeline, or the repository it installs releases from, e.g. a customer name or 'Production'.")] string? search = null,
        [Description(McpCatalogueLimit.Description + " Default 25.")] int limit = DefaultPipelineLimit,
        CancellationToken ct = default)
    {
        try
        {
            var rows = await _releasePipelines.ListReleasePipelinesAsync(solutionId, ct: ct);
            var needle = search?.Trim();
            var matched = string.IsNullOrEmpty(needle)
                ? rows
                : rows.Where(r => Has(r.Name, needle) || Has(r.ProjectName, needle)
                                  || Has(r.EnvironmentName, needle) || Has(r.EnvironmentType, needle)
                                  || Has(r.BuildPipelineName, needle) || Has(r.GithubReleaseRepositoryName, needle)).ToList();
            return CappedRows<ReleasePipelineRow>.From(matched, McpCatalogueLimit.Clamp(limit), "deployment pipelines",
                "ordered by name", "Pass search or solutionId to narrow the list.",
                CappedRows<ReleasePipelineRow>.RaiseLimitHint);
        }
        catch (ProjectAccessDeniedException)
        {
            // Same answer as an id that isn't there — see
            // ReleasePipelineService.EnsureReleasePipelineExistsAsync.
            throw new McpException($"Solution {solutionId} does not exist in this organisation.");
        }
    }

    [McpServerTool(Name = "list_deployments", ReadOnly = true)]
    [Description("Lists a deployment pipeline's deployments, newest first, with per-app outcomes. Each deployment returns its id, its number in the pipeline's history (number; the web UI calls it 'Deployment 3'), status ('proposed'/'scheduled'/'claimed'/'uploading'/'installing'/'deployed'/'failed'/'cancelled'/'handed_off'/'dismissed': 'proposed' is a deployment the pipeline prepared from a new build that is waiting for a person to approve or dismiss it in the web UI - nothing has been sent, and there is no tool to approve it; 'dismissed' is such a prepared deployment that a person dismissed (dismissReason says why, when they gave a reason) or a newer build replaced (replacedByBuildId), so nothing was ever sent; 'handed_off' means Business Central accepted the apps and will install them on its own schedule), the build it installed, scheduled/started/finished times, who triggered it, whether it was scheduled outside the environment's delivery window, any failure message, and each app's install result (an app's status is 'pending', 'uploading', 'installing', 'scheduled', 'completed', 'failed', 'skipped', 'unconfirmed', or 'refused': 'refused' is on-premises only and means the customer's gateway refused that app before anything ran for it - the file was not the app declared, or the customer's gateway settings do not allow it - so nothing was changed for it). For an on-premises service tier, tiersRestarted says whether the gateway restarted the service tiers afterwards, and gatewaySteps lists what it did around the apps in order: kind 'before-script' (the customer's own script, run before anything is installed; when it fails nothing is installed), 'restart' (one service tier, name 'SERVER / INSTANCE'; every tier on the database is restarted after the install, which signs everyone on it out) or 'after-script', each with outcome 'done', 'failed' or 'not-done' and the gateway's message. A failed deployment whose apps are all completed failed after the install: a tier did not come back or the after script failed, so the apps are in and deploying again changes nothing. tiersRestarted false with no gatewaySteps means people who stay signed in keep running the previous version until each tier is restarted. On-premises, 'unconfirmed' apps on a failed deployment mean the gateway stopped before it said what it installed: the failure message says to check the tier's apps after the gateway's next inventory, and some may well have gone in. Use it to track a deploy_build call to completion. Returns the newest 20 unless you ask for more with limit, and fewer when the deployments carry many apps, so the answer stays readable; Truncated and Note say when more were left out, and passing the oldest returned id as beforeDeploymentId reads further back (a number above 1 on the oldest row also means there are older ones). In the list, the failure message and each app's message are cut at 300 characters; pass deploymentId to read that one deployment with its failure message whole (each app's message too, unless together they are too long for one answer).")]
    public async Task<CappedRows<DeliveryHistoryRow>> ListDeliveriesAsync(
        [Description("Deployment pipeline id (from list_deployment_pipelines).")] int deploymentPipelineId,
        [Description(McpListLimit.Description)] int limit = McpListLimit.Default,
        [Description("Optional deployment id from this list: returns just that deployment, with its failure message and each app's message whole.")] int? deploymentId = null,
        [Description("Optional deployment id from this list: returns the deployments older than it, for reading further back. An id that is not this pipeline's returns nothing.")] int? beforeDeploymentId = null,
        CancellationToken ct = default)
    {
        await _releasePipelines.EnsureReleasePipelineExistsAsync(deploymentPipelineId, ct);
        if (deploymentId is not null && beforeDeploymentId is not null)
            throw new McpException("Pass deploymentId or beforeDeploymentId, not both.");
        if (deploymentId is { } id)
        {
            var one = await _deliveries.ListDeliveryHistoryAsync(deploymentPipelineId, 1, ct, onlyDeliveryId: id);
            if (one.Count == 0)
                throw new McpException($"Deployment {id} is not one of deployment pipeline {deploymentPipelineId}'s deployments.");
            return FitOneDeployment(one[0]);
        }

        // Business Central's install errors run to thousands of characters and twenty of
        // them ran past what an assistant can read in one answer (#1525). Cutting them is
        // not enough on its own: each deployment carries a row per app, so twenty
        // deployments of a five-app solution still ran past the answer budget (#1572).
        const string whole = "list_deployments with deploymentId";
        var cap = McpListLimit.Clamp(limit);
        var rows = await _deliveries.ListDeliveryHistoryAsync(
            deploymentPipelineId, cap + 1, ct, beforeDeliveryId: beforeDeploymentId);
        var shortened = rows.Select(d => d with
        {
            FailureMessage = McpListLimit.ShortenFailure(d.FailureMessage, whole),
            Apps = d.Apps.Select(a => a with { Message = McpListLimit.ShortenFailure(a.Message, whole) }).ToList(),
        }).ToList();
        return CappedRows<DeliveryHistoryRow>.From(shortened, cap, "deployments", "newest first",
            "Pass the oldest deployment's id as beforeDeploymentId to read the rest.",
            cap < McpListLimit.Max ? CappedRows<DeliveryHistoryRow>.RaiseLimitHint : null);
    }

    /// <summary>
    /// One deployment read whole, unless it is too long for one answer: a 20-app
    /// solution that failed carries a Business Central install error per app, each
    /// of which can run to thousands of characters (#1601, GBC-3). The deployment's
    /// own failure message stays whole; the per-app messages share what is left of
    /// the answer budget, and the note says so.
    /// </summary>
    private static CappedRows<DeliveryHistoryRow> FitOneDeployment(DeliveryHistoryRow row)
    {
        if (Serialized(row) <= McpAnswerBudget.Characters || row.Apps.Count == 0)
            return new CappedRows<DeliveryHistoryRow>([row], false, null);

        // The budget counts serialised characters, and the serialiser escapes quotes and
        // non-ASCII letters ("Beløb" grows), so a raw character cut can still overshoot.
        // Start from an even share of what is left and shrink until the row fits, or the
        // share reaches the list's own cut, below which nothing is gained.
        var withoutAppMessages = row with { Apps = row.Apps.Select(a => a with { Message = null }).ToList() };
        var left = McpAnswerBudget.Characters - Serialized(withoutAppMessages);
        var perApp = Math.Max(McpListLimit.MaxListFailureMessage, left / row.Apps.Count);
        var fitted = Cut(row, perApp);
        while (Serialized(fitted) > McpAnswerBudget.Characters && perApp > McpListLimit.MaxListFailureMessage)
        {
            perApp = Math.Max(McpListLimit.MaxListFailureMessage, perApp * 3 / 4);
            fitted = Cut(row, perApp);
        }

        var anyCut = fitted.Apps.Zip(row.Apps).Any(pair => !string.Equals(pair.First.Message, pair.Second.Message, StringComparison.Ordinal));
        return anyCut
            ? new CappedRows<DeliveryHistoryRow>([fitted], true,
                "Each long app message was cut so the deployment fits in one answer; the deployment's own failure message is whole. "
                + "The deployment's page in the workbench has every message in full.")
            : new CappedRows<DeliveryHistoryRow>([row], false, null);

        static DeliveryHistoryRow Cut(DeliveryHistoryRow r, int perApp) => r with
        {
            Apps = r.Apps.Select(a => a with
            {
                Message = a.Message is { } m && m.Length > perApp
                    ? m[..perApp] + "... (cut; the deployment's page in the workbench has the whole message)"
                    : a.Message,
            }).ToList(),
        };

        static int Serialized(DeliveryHistoryRow r) =>
            System.Text.Json.JsonSerializer.Serialize(r, ModelContextProtocol.McpJsonUtilities.DefaultOptions).Length;
    }

    [McpServerTool(Name = "deploy_build", ReadOnly = false, Idempotent = false)]
    [Description("Deploys a successful build to its deployment pipeline's Business Central environment NOW — uploads and installs the build's .app files, after any shared extension the build depends on that the environment lacks or has at an older version, unless the deployment pipeline turns that off. The build must be a 'ready' build of the deployment pipeline's source build pipeline, and not a preview build (isPreview true), which is check-only. A pipeline whose installs run in the environment's delivery window (deployment schedule 'OurDeliveryWindow') still deploys immediately through this tool; the deployment is recorded as outside the window when it is. Deploying runs in the background; this returns the new deployment's id immediately, which you poll with list_deployments for progress (uploading → installing → deployed/failed). The deployment uses the pipeline's own schema sync mode; this tool cannot turn on Force sync for a deployment, and there is no way to ask it to. A deployment pipeline whose environment is Production (or any other non-sandbox type) is refused unless the organisation allows agents to deploy to production; when it does, this tool deploys there immediately too, with no confirmation step. An on-premises service tier (targetIsOnPremises in list_deployment_pipelines) is deployed to through the customer's gateway, and only when the tier is a test tier: an on-premises production tier is always refused here, whatever the organisation allows for production, because a deployment there can restart the customer's service tiers. A deployment whose gateway is offline fails at once with 'The gateway was offline'. A build with objects outside the on-premises tier's licence (full objects such as tables, pages, reports and codeunits; on Business Central 14 also enums, against table ranges) is refused before anything is sent, and the refusal names the first 200 such objects and how many more; when the licence could not be read (not read yet, or the last reading is out of date) the deployment goes ahead and its log says the licence was not checked. On-premises, this tool returns once the gateway has the work, with the deployment still 'installing'; follow it with list_deployments, since a large data upgrade can take hours. To schedule for later, to deploy to Production when this tool refuses it, or to deploy a failed build again with Force sync for that one deployment, use the web UI. Requires permission to manage the solution.")]
    public async Task<PublishBuildResult> PublishBuildAsync(
        [Description("Deployment pipeline id (from list_deployment_pipelines) — carries the target environment and modes.")] int deploymentPipelineId,
        [Description("Build id to deploy (from list_pipeline_builds / list_solution_builds) — must be a 'ready' build of this pipeline's source build pipeline.")] int buildId,
        CancellationToken ct = default)
    {
        try
        {
            var deliveryId = await _deliveries.DeployNowForAgentAsync(deploymentPipelineId, buildId, ct);
            return new PublishBuildResult(
                deliveryId,
                "Deployment queued. Poll list_deployments with this deployment pipeline id to watch it upload, install, and deploy (or fail).");
        }
        catch (ProjectAccessDeniedException)
        {
            throw new McpException("You don't have permission to deploy this solution's builds — you must be someone who manages the solution.");
        }
        catch (PlanValidationException ex)
        {
            throw new McpException("Couldn't deploy that build: " + string.Join("; ", ex.Errors.Values));
        }
    }

    [McpServerTool(Name = "list_github_releases", ReadOnly = true)]
    [Description("Lists the newest 30 GitHub releases a deployment pipeline can install, newest first, with each release's tag, title, publication date and the app files attached to it. Only works for a deployment pipeline whose apps come from a repository's GitHub releases - one that deploys a build pipeline's builds is refused, and you should use list_pipeline_builds for that. Releases with no app files attached cannot be installed. Requires permission to manage the solution, and a connected GitHub account that can see the repository.")]
    public async Task<IReadOnlyList<GitHubReleaseOption>> ListGitHubReleasesAsync(
        [Description("Deployment pipeline id (from list_deployment_pipelines).")] int deploymentPipelineId,
        CancellationToken ct = default)
    {
        await _releasePipelines.EnsureReleasePipelineExistsAsync(deploymentPipelineId, ct);
        try
        {
            return await _githubReleases.ListReleasesAsync(deploymentPipelineId, ct);
        }
        catch (ProjectAccessDeniedException)
        {
            throw new McpException("You don't have permission to read this solution's releases — you must be someone who manages the solution.");
        }
        catch (PlanValidationException ex)
        {
            throw new McpException("Couldn't list the releases: " + string.Join("; ", ex.Errors.Values));
        }
        catch (GitHubApiException ex)
        {
            throw new McpException("GitHub refused to list the releases: " + ex.Message);
        }
        catch (GitHubAppNotConfiguredException ex)
        {
            // No GitHub App on this deployment. An agent gets the same sentence a
            // person sees, rather than a stack trace it can do nothing with.
            throw new McpException(ex.Message);
        }
    }

    [McpServerTool(Name = "stage_github_release", ReadOnly = false, Idempotent = true)]
    [Description("Downloads the app files attached to one GitHub release and records them as a build, so deploy_build can install them into the deployment pipeline's Business Central environment. Nothing is installed yet — this only fetches the files. Staging the same release twice returns the build already recorded rather than fetching it again. Refused when the deployment pipeline does not draw from GitHub releases, when the tag no longer exists, or when the release has no app files attached. Requires permission to manage the solution, and a connected GitHub account that can see the repository.")]
    public async Task<BuildRow> StageGitHubReleaseAsync(
        [Description("Deployment pipeline id (from list_deployment_pipelines) — says which repository the release is read from.")] int deploymentPipelineId,
        [Description("The release's tag, exactly as list_github_releases reports it (for example 'v1.2.3.0').")] string tag,
        CancellationToken ct = default)
    {
        await _releasePipelines.EnsureReleasePipelineExistsAsync(deploymentPipelineId, ct);
        try
        {
            var buildId = await _githubReleases.StageReleaseAsync(deploymentPipelineId, tag, ct);
            return await _artifacts.GetBuildRowAsync(buildId, ct)
                ?? throw new McpException($"Release {tag} was staged as build {buildId}, but the build could not be read back.");
        }
        catch (ProjectAccessDeniedException)
        {
            throw new McpException("You don't have permission to deploy this solution's builds — you must be someone who manages the solution.");
        }
        catch (PlanValidationException ex)
        {
            throw new McpException("Couldn't stage that release: " + string.Join("; ", ex.Errors.Values));
        }
        catch (GitHubApiException ex)
        {
            throw new McpException("GitHub refused: " + ex.Message);
        }
        catch (GitHubAppNotConfiguredException ex)
        {
            throw new McpException(ex.Message);
        }
    }
}

/// <summary>
/// The outcome of a <c>deploy_build</c> call — the new deployment's id and how to track it.
/// MCP-only, so its member names are the agent-facing ones.
/// </summary>
public sealed record PublishBuildResult(int DeploymentId, string Message);

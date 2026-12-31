using System.ComponentModel;
using ALDevToolbox.Domain.ValueObjects;
using ALDevToolbox.Services.ObjectExplorer.Projects;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace ALDevToolbox.Services.Mcp.Tools;

/// <summary>
/// The MCP twin of the shared extensions New Workspace copies in (#1921) and New Extension
/// offers as dependencies (#1872). See <c>.design/shared-extensions.md</c>.
/// </summary>
[McpServerToolType]
public sealed class SharedExtensionTools
{
    private readonly SharedExtensionService _shared;

    public SharedExtensionTools(SharedExtensionService shared)
    {
        _shared = shared;
    }

    [McpServerTool(Name = "list_shared_extensions", ReadOnly = true)]
    [Description("Lists the apps of the organisation's shared extensions - extensions built once in their own solution and used by several customers - at the version of each one's newest successful build. Pass an appId as sharedExtensionAppIds to generate_workspace to copy its code into the new workspace as its own extension, which keeps the app id and is the customer's to change from then on; only an app with canCopy true can be copied, and the others need their solution built again first. Or add it with its name, publisher and version as a dependency of generate_extension to depend on it without copying. A shared extension that has not built successfully yet is not listed.")]
    public async Task<IReadOnlyList<SharedExtensionApp>> ListSharedExtensionsAsync(CancellationToken ct = default) =>
        await _shared.ListAvailableAsync(ct);

    [McpServerTool(Name = "list_shared_extension_users", ReadOnly = true)]
    [Description("Lists the solutions you can see whose newest successful build uses a shared extension, with the version each was built with: who a change to that shared extension reaches. Pass the shared extension's solution id, from list_solutions (kind 'SharedExtension') or list_shared_extensions.")]
    public async Task<IReadOnlyList<SharedExtensionUse>> ListSharedExtensionUsersAsync(
        [Description("The shared extension's solution id.")] int solutionId,
        CancellationToken ct = default)
    {
        try
        {
            return await _shared.ListUsedByAsync(solutionId, ct);
        }
        catch (ProjectAccessDeniedException)
        {
            throw new McpException($"Solution {solutionId} was not found in this organisation.");
        }
    }

    [McpServerTool(Name = "get_solution_shared_symbols", ReadOnly = true)]
    [Description("Lists the shared extensions a solution's newest successful build compiled against, with the version of each, and where to download their .app files. Unpacked into each extension's .alpackages folder, they let the solution's code compile on a developer's machine. Each app carries a DownloadPath, and DownloadAllPath is one zip of them all; the user appends either to the app's base URL to fetch it (the bytes are not returned inline). Empty when the solution uses no shared extension or has not built successfully yet.")]
    public async Task<SolutionSharedSymbols> GetSolutionSharedSymbolsAsync(
        [Description("The solution's id, from list_solutions.")] int solutionId,
        CancellationToken ct = default)
    {
        List<SharedExtensionUse> packages;
        try
        {
            packages = await _shared.ListSymbolPackagesAsync(solutionId, ct);
        }
        catch (ProjectAccessDeniedException)
        {
            // A Private solution reads the same as one that does not exist, so its id is not confirmed.
            throw new McpException($"Solution {solutionId} was not found in this organisation.");
        }
        return new SolutionSharedSymbols(
            packages.Select(p => new SharedSymbolPackage(p.AppName, p.AppVersion, p.SolutionId, p.SolutionName,
                $"/artifacts/build/{p.SourceBuildId}/app/{p.SourceArtifactId}")).ToList(),
            packages.Count > 0 ? $"/solutions/{solutionId}/shared-symbols" : null);
    }
}

/// <summary>What <c>get_solution_shared_symbols</c> returns.</summary>
public sealed record SolutionSharedSymbols(IReadOnlyList<SharedSymbolPackage> Apps, string? DownloadAllPath);

/// <summary>One shared extension package a solution's newest build compiled against.</summary>
public sealed record SharedSymbolPackage(string AppName, string AppVersion, int SharedExtensionSolutionId, string SharedExtensionName, string DownloadPath);

using System.ComponentModel;
using ALDevToolbox.Services.ObjectExplorer.Projects;
using ModelContextProtocol.Server;

namespace ALDevToolbox.Services.Mcp.Tools;

/// <summary>
/// The MCP twin of the shared extensions New Workspace and New Extension offer as
/// dependencies (#1872). See <c>.design/shared-extensions.md</c>.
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
    [Description("Lists the apps of the organisation's shared extensions - extensions built once in their own solution and used by several customers - at the version of each one's newest successful build. Pass an appId as sharedExtensionAppIds to generate_workspace, or add it with its name, publisher and version as a dependency of generate_extension, to depend on it; it is never copied in. A shared extension that has not built successfully yet is not listed.")]
    public async Task<IReadOnlyList<SharedExtensionApp>> ListSharedExtensionsAsync(CancellationToken ct = default) =>
        await _shared.ListAvailableAsync(ct);
}

namespace ALDevToolbox.Startup;

/// <summary>
/// The MCP server and its tool classes. Mounted at /mcp by McpEndpoints.
/// </summary>
public static class McpRegistration
{
    /// <summary>Registers the MCP options, availability cache, tool classes and transport.</summary>
    public static IServiceCollection AddMcp(this IServiceCollection services, IConfiguration configuration)
    {
        // MCP server (Model Context Protocol). Mounted at /mcp by McpEndpoints; the
        // PAT auth handler (see AuthenticationRegistration) turns Bearer tokens into
        // the same claim set the cookie handler does, so the tools rely on IOrganizationContext
        // resolving exactly like a browser sign-in. Tool classes live under
        // Services/Mcp/Tools/ and are picked up by WithToolsFromAssembly().
        services.Configure<ALDevToolbox.Services.Mcp.McpOptions>(configuration.GetSection("Mcp"));
        // In-memory MCP toggle cache. Singleton so NavMenu's per-render lookup
        // doesn't hit the DB and race with status-code-pages scope teardown. Primed
        // at startup and updated by SystemSettingsService.SaveAsync — see
        // Services/Mcp/IMcpAvailability.cs.
        services.AddSingleton<ALDevToolbox.Services.Mcp.McpAvailabilityState>();
        services.AddSingleton<ALDevToolbox.Services.Mcp.IMcpAvailability>(
            sp => sp.GetRequiredService<ALDevToolbox.Services.Mcp.McpAvailabilityState>());
        services.AddScoped<ALDevToolbox.Services.Mcp.McpToolGate>();
        // Holds no context, only the memory cache, and a link written by one MCP request
        // is read by a later browser request - so one instance for the process.
        services.AddSingleton<ALDevToolbox.Services.Mcp.GeneratedDownloadStore>();
        services.AddScoped<ALDevToolbox.Services.Mcp.Tools.WorkspaceTools>();
        services.AddScoped<ALDevToolbox.Services.Mcp.Tools.SharedExtensionTools>();
        services.AddScoped<ALDevToolbox.Services.Mcp.Tools.CookbookTools>();
        services.AddScoped<ALDevToolbox.Services.Mcp.Tools.ObjectExplorerTools>();
        services.AddScoped<ALDevToolbox.Services.Mcp.Tools.ArtifactsTools>();
        services.AddScoped<ALDevToolbox.Services.Mcp.Tools.DeliveryTools>();
        services.AddScoped<ALDevToolbox.Services.Mcp.Tools.DeliverTools>();
        services.AddScoped<ALDevToolbox.Services.Mcp.Tools.TranslatorTools>();
        services.AddScoped<ALDevToolbox.Services.Mcp.Tools.GitHubTools>();
        services
            .AddMcpServer()
            // Stateless Streamable-HTTP: each POST is self-contained, with no
            // Mcp-Session-Id. Protocol revision 2026-07-28 removed sessions from
            // Streamable HTTP outright (SEP-2567 dropped Mcp-Session-Id, SEP-2575
            // dropped the initialize handshake), so stateless is the SDK default and
            // the `Stateless = true` we used to pass here is a no-op. Our tools are
            // synchronous request/response with no server-initiated notifications, so
            // the default suits us; if a legacy client ever needs the handshake back,
            // that is HttpServerTransportOptions.SessionMode =
            // StatefulForInitializeClients.
            //
            // What that opt-in did NOT do, contrary to what this comment used to
            // claim: rescue gateway-fronted clients such as Copilot Studio, whose
            // Azure APIM layer narrows Accept to `application/json` and so trips the
            // SDK's unconditional "must accept both application/json and
            // text/event-stream" check with a 406. Measured on SDK 1.4.1 and 2.2.0,
            // with and without the opt-in: the 406 is identical in all four
            // combinations, and the SDK answers a conforming POST with an SSE body
            // either way. Whatever the opt-in once bought those clients, it had
            // stopped buying it well before the 2.x upgrade. That case is handled by
            // Endpoints/McpAcceptCompatibility.cs instead.
            .WithHttpTransport()
            .WithToolsFromAssembly()
            // Step-up for writing tools (Administration → Tools; see
            // ".design/auth-and-audit.md"). A PAT can never confirm who is
            // using it, so it is refused. An OAuth session is allowed only when
            // the consent it runs under was approved from a session with a
            // recent second factor (OAuthEndpoints.MapAuthorizeComplete stamps
            // that), which is what makes an assistant approved before the org
            // marked the tool approve again. Read-only tools are never gated.
            //
            // Before that, a tool switched off under Administration -> Tools (or
            // site-wide) is refused here and left out of tools/list, the same
            // as its pages 404 - see McpToolGate.
            .WithRequestFilters(filters => filters.AddListToolsFilter(next => async (request, ct) =>
            {
                var result = await next(request, ct);
                var services = request.Services ?? throw new InvalidOperationException("MCP call without request services.");
                var gate = services.GetRequiredService<ALDevToolbox.Services.Mcp.McpToolGate>();
                for (var i = result.Tools.Count - 1; i >= 0; i--)
                {
                    if (!await gate.IsAvailableAsync(result.Tools[i].Name, ct)) result.Tools.RemoveAt(i);
                }
                return result;
            }).AddCallToolFilter(next => async (request, ct) =>
            {
                var name = request.Params?.Name ?? string.Empty;
                var services = request.Services ?? throw new InvalidOperationException("MCP call without request services.");
                await services.GetRequiredService<ALDevToolbox.Services.Mcp.McpToolGate>().EnsureAvailableAsync(name, ct);

                // Counted for the Usage pages just before the call runs, so a call
                // the tool switch or step-up refuses is not counted; by name only,
                // never its arguments, and only a name the catalogue knows, so a
                // client cannot fill the table with made-up ones (.design/usage.md).
                void CountUse()
                {
                    var caller = request.User ?? services.GetRequiredService<IHttpContextAccessor>().HttpContext?.User;
                    if (ALDevToolbox.Domain.Tools.McpToolCatalog.Find(name) is not null
                        && ALDevToolbox.Endpoints.ActivityRecording.TryReadIds(caller, out var usageOrgId, out var usageUserId))
                    {
                        services.GetRequiredService<ALDevToolbox.Services.Activity.ActivityBuffer>()
                            .Record(usageOrgId, usageUserId, ALDevToolbox.Domain.Entities.ActivityChannel.Mcp, name);
                    }
                }

                // Step-up governs only the tools that change something.
                if (ALDevToolbox.Domain.Tools.McpToolCatalog.Find(name) is not { Writes: true, Tool: { } key })
                {
                    CountUse();
                    return await next(request, ct);
                }
                var tools = services.GetRequiredService<ALDevToolbox.Services.Tools.ToolEnablement>();
                if (!await tools.RequiresStepUpAsync(key, ct))
                {
                    CountUse();
                    return await next(request, ct);
                }
                // The transport sets request.User from the HTTP principal; the
                // accessor is the fallback so a future SDK change cannot turn
                // this check into a silent allow.
                var user = request.User
                    ?? services.GetRequiredService<IHttpContextAccessor>().HttpContext?.User;
                if (user?.HasClaim(c => c.Type == "pat_id") != false)
                {
                    throw new ModelContextProtocol.McpException(
                        $"{name} needs the person to confirm it's them first, which a personal access token cannot do. "
                        + "Connect this assistant through the permission screen on the MCP page instead of a token, then try again.");
                }
                var consents = services.GetRequiredService<ALDevToolbox.Services.OAuth.OAuthConsentService>();
                if (!await consents.WasApprovedWithStrongAuthAsync(user, ct))
                {
                    throw new ModelContextProtocol.McpException(
                        $"{name} needs the person to confirm it's them first. "
                        + "Approve this assistant again from the MCP page's permission screen, then try again.");
                }
                CountUse();
                return await next(request, ct);
            }));
        return services;
    }
}

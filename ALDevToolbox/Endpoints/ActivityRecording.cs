using System.Security.Claims;
using ALDevToolbox.Domain.Entities;
using ALDevToolbox.Services;
using ALDevToolbox.Services.Activity;
using Microsoft.AspNetCore.Components.Endpoints;

namespace ALDevToolbox.Endpoints;

/// <summary>
/// Counts each page a signed-in person opens, under the area it belongs to, for the
/// Usage pages (<c>.design/usage.md</c>). A page is a GET that a Razor page answered
/// with a success: a full load or an enhanced navigation alike, never a script, an
/// API call, a redirect or an error page. Only the area is counted; the address is not
/// kept. The count costs a dictionary update, never a query.
/// </summary>
internal static class ActivityRecording
{
    public static IApplicationBuilder UseActivityRecording(this IApplicationBuilder app)
    {
        app.Use(async (ctx, next) =>
        {
            await next();
            if (!HttpMethods.IsGet(ctx.Request.Method) || ctx.Response.StatusCode != StatusCodes.Status200OK) return;
            if (ctx.GetEndpoint()?.Metadata.GetMetadata<ComponentTypeMetadata>() is null) return;
            if (!TryReadIds(ctx.User, out var orgId, out var userId)) return;
            ctx.RequestServices.GetRequiredService<ActivityBuffer>()
                .Record(orgId, userId, ActivityChannel.Web, ActivityAreas.ForPath(ctx.Request.Path));
        });
        return app;
    }

    /// <summary>The organisation and person a signed-in request acts for; false when either is missing.</summary>
    internal static bool TryReadIds(ClaimsPrincipal? user, out int organizationId, out int userId)
    {
        organizationId = 0;
        userId = 0;
        return user?.Identity?.IsAuthenticated == true
            && int.TryParse(user.FindFirstValue(HttpOrganizationContext.OrganizationIdClaim), out organizationId)
            && int.TryParse(user.FindFirstValue(HttpOrganizationContext.UserIdClaim), out userId);
    }
}

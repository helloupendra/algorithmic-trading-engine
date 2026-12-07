using System.Reflection;
using System.Security.Claims;
using AlgoTrading.Domain.Constants;
using Microsoft.AspNetCore.SignalR;

namespace AlgoTrading.Api.Security;

/// <summary>
/// A view-only account (<see cref="UserRoles.Viewer"/>): it reads the product and changes nothing.
/// </summary>
/// <remarks>
/// One rule, checked on every request by <see cref="ViewOnlyGuard"/>, so an endpoint written tomorrow is closed to a
/// Viewer the day it is written rather than the day someone remembers:
/// <list type="bullet">
/// <item>every request other than GET, HEAD and OPTIONS is refused, unless its action carries
/// <see cref="ViewerMayCallAttribute"/>: the person's own session (sign in, refresh, sign out, their own password,
/// accepting their invite), and nothing else;</item>
/// <item>a GET that changes something anyway, or that reads the desk's own machinery, carries
/// <see cref="ViewerRefusedAttribute"/> and is refused as well;</item>
/// <item>on the live feed hub, a method a Viewer may invoke carries <see cref="ViewerMayCallAttribute"/>; any other is
/// refused (<see cref="ViewOnlyHubFilter"/>).</item>
/// </list>
/// ViewOnlyAccessTests walks every endpoint the API maps and holds this to account. Hiding a button is not access
/// control; this is.
/// </remarks>
public static class ViewOnly
{
    public const string Message = UserRoles.ViewOnlyMessage;

    /// <summary>True when the signed-in caller holds the Viewer role.</summary>
    public static bool IsViewer(this ClaimsPrincipal? user)
        => user?.Identity?.IsAuthenticated == true && user.IsInRole(UserRoles.Viewer);

    /// <summary>GET, HEAD and OPTIONS: the methods that only read.</summary>
    public static bool IsRead(string method)
        => HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsOptions(method);

    /// <summary>Whether a Viewer's <paramref name="method"/> request to <paramref name="endpoint"/> is refused.</summary>
    public static bool Refuses(string method, Endpoint? endpoint)
    {
        var metadata = endpoint?.Metadata;

        // The hub's handshake is a POST and so are long-polling sends; what a Viewer may do over the connection is
        // decided method by method, by ViewOnlyHubFilter.
        if (metadata?.GetMetadata<HubMetadata>() is not null) return false;

        if (metadata?.GetMetadata<ViewerRefusedAttribute>() is not null) return true;
        if (IsRead(method)) return false;
        return metadata?.GetMetadata<ViewerMayCallAttribute>() is null;
    }

    /// <summary>Refuses a Viewer's writes, everywhere. Runs after authentication and before the endpoint.</summary>
    public static IApplicationBuilder UseViewOnlyGuard(this IApplicationBuilder app) => app.UseMiddleware<ViewOnlyGuard>();
}

/// <summary>
/// A write a view-only account still needs: its own session. The allow-list is short on purpose, and
/// ViewOnlyAccessTests names every member; adding one is a decision, not a convenience.
/// </summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public sealed class ViewerMayCallAttribute(string reason) : Attribute
{
    /// <summary>Why a person who may change nothing still needs this.</summary>
    public string Reason { get; } = reason;
}

/// <summary>
/// A GET a view-only account may not call: it changes something (starts, syncs, sends, writes, spends a vendor's
/// limits), or it reads the desk's own machinery (feed processes, broker sessions, the kill switch's who and why).
/// </summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public sealed class ViewerRefusedAttribute(string reason) : Attribute
{
    /// <summary>What the GET does that a Viewer must not set off or see.</summary>
    public string Reason { get; } = reason;
}

/// <summary>Answers 403 to a Viewer's request that <see cref="ViewOnly.Refuses"/> names.</summary>
public sealed class ViewOnlyGuard(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context)
    {
        if (context.User.IsViewer() && ViewOnly.Refuses(context.Request.Method, context.GetEndpoint()))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsJsonAsync(new { message = ViewOnly.Message }, context.RequestAborted);
            return;
        }

        await next(context);
    }
}

/// <summary>
/// The hub's half of the rule: a Viewer receives pushes, and may invoke only the methods marked
/// <see cref="ViewerMayCallAttribute"/>, which shape what its own connection is sent.
/// </summary>
public sealed class ViewOnlyHubFilter : IHubFilter
{
    public ValueTask<object?> InvokeMethodAsync(
        HubInvocationContext invocationContext,
        Func<HubInvocationContext, ValueTask<object?>> next)
    {
        if (invocationContext.Context.User.IsViewer()
            && invocationContext.HubMethod.GetCustomAttribute<ViewerMayCallAttribute>() is null)
        {
            throw new HubException(ViewOnly.Message);
        }

        return next(invocationContext);
    }
}

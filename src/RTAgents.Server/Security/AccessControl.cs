using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace RTAgents.Server.Security;

/// <summary>Permission names checked by the server. UIs may hide widgets, but only these checks protect actions.</summary>
public static class Permissions
{
    public const string JobView = "job.view";
    public const string JobStart = "job.start";
    public const string JobCancel = "job.cancel";
    public const string SpecApprove = "spec.approve";
    public const string PlanReview = "plan.review";      // may act on a plan-review step assigned to one of the user's roles
    public const string AuditView = "audit.view";
    public const string IdentityView = "identity.view";  // may see real patient identity (future: re-identification)
    public const string PlanAsk = "plan.ask";            // may ask the read-only plan assistant questions

    public static readonly string[] All = [JobView, JobStart, JobCancel, SpecApprove, PlanReview, AuditView, IdentityView, PlanAsk];
}

/// <summary>Dashboard widgets the UIs know how to render. Roles list the ones they show, in order.</summary>
public static class Widgets
{
    public static readonly IReadOnlyDictionary<string, string> Catalog = new Dictionary<string, string>
    {
        ["JobQueue"] = "Planning jobs and their status",
        ["SimQueue"] = "CT simulation → planning handoff queue",
        ["AgentActivity"] = "Live progress of the planning agents",
        ["SpecReview"] = "Planning goals awaiting approval",
        ["PlanReview"] = "Draft plan: goals, DVH, QA, approval step",
        ["IterationHistory"] = "Optimization iterations and critic verdicts",
        ["InstitutionalReports"] = "PCT, DVH summary and other institutional reports",
        ["ApprovalChain"] = "Who has approved, who is next",
        ["AuditTrail"] = "Decisions and actions with user and time",
        ["PlanChat"] = "Ask the plan assistant about this plan (read-only)",
    };
}

public sealed class RoleDefinition
{
    public List<string> AdGroups { get; set; } = [];
    public List<string> Dashboard { get; set; } = [];
    public List<string> Permissions { get; set; } = [];
}

/// <summary>Bound from configuration section <c>RTAgents:Access</c>.</summary>
public sealed class AccessOptions
{
    public Dictionary<string, RoleDefinition> Roles { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Plan review steps, in order, by role name. Every step must approve; any step can send the plan back.</summary>
    public List<string> ApprovalChain { get; set; } = [];

    /// <summary>Four-eyes rule: one person cannot approve two steps of the same plan review.</summary>
    public bool RequireDistinctApprovers { get; set; } = true;

    public IEnumerable<string> Validate()
    {
        foreach (var (name, role) in Roles)
        {
            foreach (var p in role.Permissions.Where(p => !Security.Permissions.All.Contains(p)))
                yield return $"Role '{name}': unknown permission '{p}'.";
            foreach (var w in role.Dashboard.Where(w => !Widgets.Catalog.ContainsKey(w)))
                yield return $"Role '{name}': unknown widget '{w}'.";
            if (role.AdGroups.Count == 0) yield return $"Role '{name}' has no adGroups; nobody can hold it.";
        }
        foreach (var step in ApprovalChain.Where(s => !Roles.ContainsKey(s)))
            yield return $"Approval chain step '{step}' is not a defined role.";
        foreach (var step in ApprovalChain.Where(s => Roles.TryGetValue(s, out var r) && !r.Permissions.Contains(Security.Permissions.PlanReview)))
            yield return $"Approval chain step '{step}' lacks the '{Security.Permissions.PlanReview}' permission.";
    }
}

/// <summary>What one signed-in user may see and do.</summary>
public sealed record UserAccess(string Name, IReadOnlyList<string> Roles, IReadOnlyList<string> Permissions, IReadOnlyList<string> Dashboard)
{
    public bool Has(string permission) => Permissions.Contains(permission);
    public bool InRole(string role) => Roles.Contains(role, StringComparer.OrdinalIgnoreCase);
}

public sealed class AccessResolver(IOptionsMonitor<AccessOptions> options)
{
    public AccessOptions Options => options.CurrentValue;

    /// <summary>
    /// A role applies when the user is in any of its AD groups. With Negotiate (Windows) authentication,
    /// <see cref="ClaimsPrincipal.IsInRole"/> checks Windows group membership, e.g. "HOSPITAL\RT-Planners".
    /// </summary>
    public UserAccess Resolve(ClaimsPrincipal user)
    {
        var name = user.Identity?.Name ?? "unknown";
        var roles = Options.Roles.Where(kv => kv.Value.AdGroups.Any(user.IsInRole)).ToList();
        return new UserAccess(
            name,
            roles.Select(r => r.Key).ToList(),
            roles.SelectMany(r => r.Value.Permissions).Distinct().ToList(),
            roles.SelectMany(r => r.Value.Dashboard).Distinct().ToList());
    }
}

public static class PermissionEndpointExtensions
{
    /// <summary>403 unless the signed-in user holds <paramref name="permission"/> through one of their roles.</summary>
    public static TBuilder RequirePermission<TBuilder>(this TBuilder builder, string permission) where TBuilder : IEndpointConventionBuilder =>
        builder.AddEndpointFilter(async (ctx, next) =>
        {
            var access = ctx.HttpContext.RequestServices.GetRequiredService<AccessResolver>().Resolve(ctx.HttpContext.User);
            if (!access.Has(permission))
                return Results.Json(new { error = $"Requires permission '{permission}'.", roles = access.Roles }, statusCode: StatusCodes.Status403Forbidden);
            ctx.HttpContext.Items[typeof(UserAccess)] = access;
            return await next(ctx);
        });

    public static UserAccess Access(this HttpContext http) =>
        http.Items[typeof(UserAccess)] as UserAccess ?? http.RequestServices.GetRequiredService<AccessResolver>().Resolve(http.User);
}

/// <summary>
/// Development-only sign-in: the user name and AD groups come from request headers
/// (<c>X-RTAgents-User</c>, <c>X-RTAgents-Groups</c>, comma-separated). Refused outside the Development environment.
/// </summary>
public sealed class DevHeaderAuthHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "DevHeader";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var user = Request.Headers["X-RTAgents-User"].ToString();
        if (string.IsNullOrWhiteSpace(user)) return Task.FromResult(AuthenticateResult.NoResult());
        var claims = new List<Claim> { new(ClaimTypes.Name, user) };
        claims.AddRange(Request.Headers["X-RTAgents-Groups"].ToString()
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(g => new Claim(ClaimTypes.Role, g)));
        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, SchemeName));
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, SchemeName)));
    }
}

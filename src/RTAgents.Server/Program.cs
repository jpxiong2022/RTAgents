using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Negotiate;
using Microsoft.AspNetCore.Authorization;
using RTAgents.Core;
using RTAgents.Core.Api;
using RTAgents.Server.Jobs;
using RTAgents.Server.Security;

// RTAgents.Server — one API for every UI (Avalonia desktop, Blazor web). See docs/ARCHITECTURE.md §12a.
//   REST  /api/*        jobs, reviews, dashboards (permission-checked)
//   Live  /hubs/jobs    SignalR "jobEvent" messages
var builder = WebApplication.CreateBuilder(args);

builder.Services.Configure<ServerOptions>(builder.Configuration.GetSection("RTAgents"));
builder.Services.Configure<AccessOptions>(builder.Configuration.GetSection("RTAgents:Access"));
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));

var serverOptions = builder.Configuration.GetSection("RTAgents").Get<ServerOptions>() ?? new ServerOptions();
if (serverOptions.Auth.Mode.Equals("Development", StringComparison.OrdinalIgnoreCase))
{
    if (!builder.Environment.IsDevelopment())
        throw new InvalidOperationException("RTAgents:Auth:Mode 'Development' (header sign-in) is only allowed in the Development environment.");
    builder.Services.AddAuthentication(DevHeaderAuthHandler.SchemeName)
        .AddScheme<AuthenticationSchemeOptions, DevHeaderAuthHandler>(DevHeaderAuthHandler.SchemeName, _ => { });
}
else
{
    // Windows integrated sign-in (Kerberos/NTLM) for domain users; group membership drives roles.
    builder.Services.AddAuthentication(NegotiateDefaults.AuthenticationScheme).AddNegotiate();
}
builder.Services.AddAuthorization(o => o.FallbackPolicy = new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build());
builder.Services.AddSignalR().AddJsonProtocol(o => o.PayloadSerializerOptions.Converters.Add(new JsonStringEnumConverter()));

builder.Services.AddSingleton<AccessResolver>();
builder.Services.AddSingleton(sp => new JobStore(Path.Combine(Path.GetFullPath(serverOptions.DataDirectory), "jobs.db")));
builder.Services.AddSingleton<JobRunner>();
builder.Services.AddSingleton<LlmTransport>(_ => new LlmTransport());
builder.Services.AddSingleton<PlanChatService>();

var app = builder.Build();

var accessProblems = app.Services.GetRequiredService<AccessResolver>().Options.Validate().ToList();
if (accessProblems.Count > 0)
    throw new InvalidOperationException("RTAgents:Access configuration problems:\n  - " + string.Join("\n  - ", accessProblems));
app.Services.GetRequiredService<JobRunner>(); // marks jobs left over from a previous run as Interrupted

app.UseAuthentication();
app.UseAuthorization();

// Web dashboard (RTAgents.Web, Blazor WebAssembly incl. /_framework) served from the same origin as the API, so the
// browser's Windows sign-in covers every API call. The app shell is public; all data comes from permission-checked /api routes.
app.MapStaticAssets().AllowAnonymous();

app.MapGet("/api/health", () => Results.Ok(new { status = "ok" })).AllowAnonymous();
// Lets UIs show a "sign in as" picker in Development (header sign-in); in production the browser/OS signs in.
app.MapGet("/api/auth-mode", () => Results.Ok(new AuthModeResponse(serverOptions.Auth.Mode))).AllowAnonymous();

// ---- Who am I: roles, permissions and the dashboard layout for this user ------------------------------------
app.MapGet("/api/me", (HttpContext http, AccessResolver access) =>
{
    var me = access.Resolve(http.User);
    return Results.Ok(new MeResponse(me.Name, me.Roles, me.Permissions,
        me.Dashboard.Select(w => new WidgetInfo(w, Widgets.Catalog[w])).ToList()));
});
app.MapGet("/api/widgets", () => Results.Ok(Widgets.Catalog));

// ---- Jobs ----------------------------------------------------------------------------------------------------
var jobs = app.MapGroup("/api/jobs");

jobs.MapGet("/", (JobStore store) => Results.Ok(store.List())).RequirePermission(Permissions.JobView);

jobs.MapPost("/", (StartJobRequest req, HttpContext http, JobRunner runner) =>
{
    var (job, error) = runner.Start(req, http.Access().Name);
    return job is null ? Results.BadRequest(new { error }) : Results.Created($"/api/jobs/{job.Id}", job);
}).RequirePermission(Permissions.JobStart);

jobs.MapGet("/{id}", (string id, JobStore store, AccessResolver access) => store.Get(id) is { } j
    ? Results.Ok(new JobDetail(j, store.Reviews(id), access.Options.ApprovalChain))
    : Results.NotFound()).RequirePermission(Permissions.JobView);

jobs.MapGet("/{id}/events", (string id, long? after, JobStore store) =>
    Results.Ok(store.Events(id, after ?? 0))).RequirePermission(Permissions.JobView);

jobs.MapGet("/{id}/report", (string id, JobStore store, CancellationToken ct) => RunFile(store, id, "report.md", "text/markdown", ct))
    .RequirePermission(Permissions.JobView);

jobs.MapGet("/{id}/context", (string id, JobStore store, CancellationToken ct) => RunFile(store, id, "context.json", "application/json", ct))
    .RequirePermission(Permissions.JobView);

jobs.MapGet("/{id}/dvh", (string id, JobStore store, CancellationToken ct) => RunFile(store, id, "dvh.json", "application/json", ct))
    .RequirePermission(Permissions.JobView);

// Institutional report files (PCT, DVHSummary). Name must be a plain file name inside the job's reports folder.
jobs.MapGet("/{id}/reports/{file}", (string id, string file, JobStore store, CancellationToken ct) =>
    file != Path.GetFileName(file) || file.StartsWith('.') ? Task.FromResult(Results.BadRequest()) : RunFile(store, id, Path.Combine("reports", file),
        Path.GetExtension(file) == ".json" ? "application/json" : "text/plain", ct))
    .RequirePermission(Permissions.JobView);

jobs.MapGet("/{id}/audit", (string id, JobStore store, CancellationToken ct) => RunFile(store, id, "audit.jsonl", "application/x-ndjson", ct))
    .RequirePermission(Permissions.AuditView);

// Review decision for whatever the job is waiting on (spec, or the current plan-review step). Role and
// four-eyes checks happen in the gate; the generic permission check is per step.
jobs.MapPost("/{id}/review", (string id, ReviewRequest body, HttpContext http, JobRunner runner) =>
{
    var gate = runner.GateFor(id);
    if (gate is null) return Results.Conflict(new { error = "Job is not running." });
    var (result, message) = gate.Submit(http.Access(), body.Approve, body.Comment);
    return result switch
    {
        ReviewSubmitResult.Accepted => Results.Ok(new { message }),
        ReviewSubmitResult.NoPendingReview => Results.Conflict(new { error = message }),
        ReviewSubmitResult.Forbidden => Results.Json(new { error = message }, statusCode: StatusCodes.Status403Forbidden),
        _ => Results.BadRequest(new { error = message }),
    };
});

// "Ask about this plan": read-only assistant. Reading the conversation needs job.view; asking needs plan.ask.
jobs.MapGet("/{id}/chat", (string id, JobStore store) => store.Get(id) is null ? Results.NotFound() : Results.Ok(store.Chat(id)))
    .RequirePermission(Permissions.JobView);

jobs.MapPost("/{id}/chat", async (string id, AskRequest body, HttpContext http, PlanChatService chat, CancellationToken ct) =>
{
    try { return Results.Ok(await chat.AskAsync(id, http.Access(), body.Message ?? "", ct)); }
    catch (PlanChatException ex) { return Results.Json(new { error = ex.Message }, statusCode: ex.StatusCode); }
}).RequirePermission(Permissions.PlanAsk);

jobs.MapPost("/{id}/cancel", (string id, HttpContext http, JobRunner runner) =>
    runner.Cancel(id, http.Access().Name) ? Results.Accepted() : Results.Conflict(new { error = "Job is not running." }))
    .RequirePermission(Permissions.JobCancel);

app.MapHub<JobsHub>("/hubs/jobs");
app.MapFallbackToFile("index.html").AllowAnonymous();

// Run-folder files are rewritten by the workflow while UIs poll them: read share-friendly, retry briefly, and answer 503
// (try again) rather than 500 if the file is still busy.
static async Task<IResult> RunFile(JobStore store, string id, string relative, string contentType, CancellationToken ct)
{
    var j = store.Get(id);
    var path = j is null ? null : Path.Combine(j.RunDirectory, relative);
    if (path is null || !File.Exists(path)) return Results.NotFound();
    try { return Results.Text(await AtomicFile.ReadAllTextAsync(path, ct), contentType); }
    catch (IOException) { return Results.Json(new { error = "The job is updating this file; try again in a moment." }, statusCode: StatusCodes.Status503ServiceUnavailable); }
}

app.Run();

public partial class Program;

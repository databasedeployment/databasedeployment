using System.Text.Json;
using SchemaDiff.Core.Connections;
using SchemaDiff.Web;

// A published build carries wwwroot next to the executable. Using that folder as the content root
// lets it serve the page from wherever it is started. A development run has no wwwroot there and
// keeps the project folder.
var published = Directory.Exists(Path.Combine(AppContext.BaseDirectory, "wwwroot"));
var builder = WebApplication.CreateBuilder(published
    ? new WebApplicationOptions { Args = args, ContentRootPath = AppContext.BaseDirectory }
    : new WebApplicationOptions { Args = args });
builder.WebHost.UseUrls(HostSettings.ListenUrl(args));
builder.Services.AddSingleton(_ => RecentConnections.ForCurrentUser());
builder.Services.AddSingleton(_ => ConnectionCapabilities.ForCurrentPlatform());
builder.Services.AddSingleton(_ => new CompareService());

var app = builder.Build();

app.UseDefaultFiles();

// Static files are revalidated on every request. With the default heuristic caching the browser may
// serve an old app.js, and a fixed bug would still look broken. "no-cache" does not download the file
// again, it only checks the ETag.
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = context =>
        context.Context.Response.Headers.CacheControl = "no-cache, must-revalidate",
});

var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);

app.MapGet("/api/health", () => Results.Ok(new { status = "ok" }));

// Connections

app.MapGet("/api/connections/capabilities", (ConnectionCapabilities capabilities, RecentConnections recent) =>
    Results.Ok(capabilities.ToDto(recent)));

app.MapGet("/api/connections/recent", (RecentConnections recent) =>
    Results.Ok(recent.All.Select(ConnectionMapping.ToDto)));

app.MapDelete("/api/connections/recent/{id}", (string id, RecentConnections recent) =>
{
    recent.Forget(id);
    return Results.NoContent();
});

app.MapPost("/api/connections/test", async (
    ConnectionDto dto, RecentConnections recent, ConnectionCapabilities capabilities, CancellationToken ct) =>
{
    if (ConnectionMapping.ServerNameError(dto.Server) is { } serverError)
        return Results.BadRequest(new { error = serverError });
    if (Unsupported(capabilities, dto) is { } unsupported) return unsupported;

    var probe = await SqlServerExplorer.TestAsync(ConnectionMapping.ToConnectionInfo(dto, recent), ct);
    return Results.Json(probe, json);
});

app.MapPost("/api/connections/databases", async (
    ConnectionDto dto, RecentConnections recent, ConnectionCapabilities capabilities, CancellationToken ct) =>
{
    if (ConnectionMapping.ServerNameError(dto.Server) is { } serverError)
        return Results.BadRequest(new { error = serverError });
    if (Unsupported(capabilities, dto) is { } unsupported) return unsupported;

    try
    {
        var databases = await SqlServerExplorer.ListDatabasesAsync(ConnectionMapping.ToConnectionInfo(dto, recent), ct);
        return Results.Ok(databases);
    }
    catch (Exception ex) when (ex is Microsoft.Data.SqlClient.SqlException or InvalidOperationException)
    {
        return Results.BadRequest(new { error = ex.Message.Split('\n')[0].Trim() });
    }
});

// Comparison

app.MapPost("/api/compare", (
    CompareRequest request, CompareService compare, RecentConnections recent, ConnectionCapabilities capabilities) =>
{
    if (string.IsNullOrWhiteSpace(request.Source?.Server) || string.IsNullOrWhiteSpace(request.Target?.Server))
        return Results.BadRequest(new { error = "Source and target server are required." });
    if ((ConnectionMapping.ServerNameError(request.Source.Server) ?? ConnectionMapping.ServerNameError(request.Target.Server)) is { } serverError)
        return Results.BadRequest(new { error = serverError });
    if ((Unsupported(capabilities, request.Source) ?? Unsupported(capabilities, request.Target)) is { } unsupported)
        return unsupported;

    if (string.IsNullOrWhiteSpace(request.Source.Database) || string.IsNullOrWhiteSpace(request.Target.Database))
        return Results.BadRequest(new { error = "Select a source and a target database." });

    var source = ConnectionMapping.ToConnectionInfo(request.Source, recent);
    var target = ConnectionMapping.ToConnectionInfo(request.Target, recent);

    recent.Remember(source, request.Source.RememberPassword);
    recent.Remember(target, request.Target.RememberPassword);

    var session = compare.Start(source, target, request.Options ?? new CompareOptionsDto());
    return Results.Ok(new { runId = session.Id, source = source.Label, target = target.Label });
});

app.MapGet("/api/runs/{id}", (string id, CompareService compare) =>
{
    var session = compare.Get(id);
    if (session is null) return Results.NotFound();
    if (session.Error is not null) return Results.Ok(new { finished = true, error = session.Error });
    return Results.Ok(new { finished = session.Finished, result = session.Dto });
});

// The tab was closed. Everything the session holds (two full snapshots and the result) is released
// and a running comparison is cancelled. The browser calls this with navigator.sendBeacon while the
// tab closes. A beacon never reads the response, so the answer is always 204, and a session that no
// longer exists counts as already gone.
app.MapPost("/api/runs/{id}/dispose", (string id, CompareService compare) =>
{
    compare.Dispose(id);
    return Results.NoContent();
});

// The tab is still open. This is the only way to tell apart sessions whose close notification
// never arrives because the browser crashed or was killed.
app.MapPost("/api/runs/{id}/touch", (string id, CompareService compare) =>
{
    var session = compare.Get(id);
    if (session is null) return Results.NotFound();
    session.Touch();
    return Results.NoContent();
});

// Both definitions of one object of a finished comparison, for the side by side view.
app.MapGet("/api/runs/{id}/detail", (string id, string? type, string? schema, string? name, CompareService compare) =>
{
    var session = compare.Get(id);
    if (session is null) return Results.NotFound();
    if (string.IsNullOrEmpty(type) || schema is null || string.IsNullOrEmpty(name))
        return Results.BadRequest(new { error = "type, schema and name are required." });

    var detail = CompareService.Detail(session, type, schema, name);
    return detail is null ? Results.NotFound() : Results.Ok(detail);
});

// Deployment script and rollback for the objects selected in the tree.
app.MapPost("/api/runs/{id}/script", (string id, ScriptRequest request, CompareService compare) =>
{
    var session = compare.Get(id);
    if (session is null) return Results.NotFound();

    var generatedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
    var script = CompareService.Script(session, request, generatedAt);
    return script is null
        ? Results.Conflict(new { error = "The comparison is not finished yet." })
        : Results.Ok(script);
});

// Runs a reviewed script on the target. The browser follows the messages on the events stream.
app.MapPost("/api/runs/{id}/execute", (string id, ExecuteRequest request, CompareService compare) =>
{
    var session = compare.Get(id);
    if (session?.Comparison is null) return Results.NotFound();
    if (string.IsNullOrWhiteSpace(request.Sql)) return Results.BadRequest(new { error = "The script is empty." });

    var run = compare.Execute(session, request.Sql);
    return run is null
        ? Results.Conflict(new { error = "A script is already running on this target." })
        : Results.Ok(new { started = true, target = session.TargetLabel });
});

app.MapPost("/api/runs/{id}/execute/cancel", (string id, CompareService compare) =>
{
    var run = compare.Get(id)?.Execution;
    if (run is null) return Results.NotFound();
    run.Cancel();
    return Results.Ok(new { cancelled = true });
});

// Messages of the script run as Server-Sent Events, like the Messages tab of SSMS: "message" for
// every line or result grid, "progress" with the finished batches, then one "finished" event.
app.MapGet("/api/runs/{id}/execute/events", async (string id, HttpContext context, CompareService compare, CancellationToken ct) =>
{
    var run = compare.Get(id)?.Execution;
    if (run is null)
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        return;
    }

    ServerSentEvents.Prepare(context.Response);
    var sent = 0;
    try
    {
        while (!ct.IsCancellationRequested)
        {
            var changed = run.Changed;
            var finished = run.Finished;

            foreach (var message in run.MessagesFrom(sent))
            {
                await ServerSentEvents.WriteAsync(context.Response, "message", message, json, ct);
                sent++;
            }
            await ServerSentEvents.WriteAsync(context.Response, "progress",
                new { done = run.DoneBatches, total = run.TotalBatches }, json, ct);

            if (finished)
            {
                await ServerSentEvents.WriteAsync(context.Response, "finished",
                    new { success = run.Success, cancelled = run.Cancelled }, json, ct);
                break;
            }

            await changed.WaitAsync(ct);
        }
    }
    catch (OperationCanceledException)
    {
        // The browser went away. The script keeps running to its end.
    }
});

app.MapPost("/api/runs/{id}/cancel", (string id, CompareService compare) =>
{
    var session = compare.Get(id);
    if (session is null) return Results.NotFound();
    session.Cancel();
    return Results.Ok(new { cancelled = true });
});

// Progress of a comparison as Server-Sent Events: "progress" while it runs, then a single
// "result" or "failed" event, after which the stream ends.
app.MapGet("/api/runs/{id}/events", async (string id, HttpContext context, CompareService compare, CancellationToken ct) =>
{
    var session = compare.Get(id);
    if (session is null)
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        return;
    }

    ServerSentEvents.Prepare(context.Response);

    try
    {
        while (!ct.IsCancellationRequested)
        {
            // Take the signal before reading the state, otherwise a run that finishes in between is missed.
            var changed = session.Changed;

            if (session.Finished)
            {
                if (session.Error is not null)
                    await ServerSentEvents.WriteAsync(context.Response, "failed", new { error = session.Error }, json, ct);
                else if (session.Dto is { } dto)
                    await ServerSentEvents.WriteAsync(context.Response, "result", dto, json, ct);
                break;
            }

            await ServerSentEvents.WriteAsync(context.Response, "progress", new
            {
                source = session.SourceLabel,
                target = session.TargetLabel,
                percent = session.Percent,
                etaSeconds = session.EtaSeconds,
                phase = session.Phase,
            }, json, ct);

            await changed.WaitAsync(ct);
        }
    }
    catch (OperationCanceledException)
    {
        // The browser closed the stream. The comparison goes on in the background.
    }
});

app.Run();

// A method the dialog does not offer here, such as Windows Authentication on Linux, is refused
// with a clear message instead of a login error from SQL Server.
static IResult? Unsupported(ConnectionCapabilities capabilities, ConnectionDto dto) =>
    capabilities.Supports(ConnectionMapping.ParseAuthentication(dto.Authentication))
        ? null
        : Results.BadRequest(new { error = ConnectionCapabilities.UnsupportedMethod });

/// <summary>Entry point type, public so integration tests can host the app in memory.</summary>
public partial class Program;

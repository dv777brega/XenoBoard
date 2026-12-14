using System.Net;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using XenoBoard.Data;

var builder = WebApplication.CreateBuilder(args);
if (string.IsNullOrEmpty(builder.Configuration["urls"]))
    builder.WebHost.UseUrls("http://localhost:5180");
builder.WebHost.ConfigureKestrel(options =>
{
    options.AddServerHeader = false;
    options.Limits.MaxRequestBodySize = 65536;
});
builder.Services.AddSingleton<BoardStore>();
builder.Services.AddSingleton<Codex>();
builder.Services.AddSingleton<Dispatcher>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<Dispatcher>());
builder.Services.AddResponseCompression();
builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);

var app = builder.Build();
app.UseExceptionHandler(handler => handler.Run(ctx =>
    Results.InternalServerError(new { error = "Unexpected server error." }).ExecuteAsync(ctx)));
app.UseStatusCodePages(ctx => ctx.HttpContext.Response.WriteAsJsonAsync(new
{
    error = ctx.HttpContext.Response.StatusCode switch
    {
        404 => "Resource not found.",
        413 => "Request too large.",
        415 => "Use application/json.",
        _ => "Invalid request."
    }
}));
app.Use(async (ctx, next) =>
{
    var request = ctx.Request;
    var headers = ctx.Response.Headers;
    headers.XContentTypeOptions = "nosniff";
    headers.XFrameOptions = "DENY";
    headers.ContentSecurityPolicy = "default-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; font-src 'self' data:; base-uri 'self'; frame-ancestors 'none'; object-src 'none'";
    headers["Referrer-Policy"] = "no-referrer";
    if (request.Path.StartsWithSegments("/api")) headers.CacheControl = "no-store";

    // Reject cross-origin browser actions and unexpected hostnames even on loopback.
    var origin = request.Headers.Origin.ToString();
    if (ctx.Connection.RemoteIpAddress is not { } ip || !IPAddress.IsLoopback(ip)
        || request.Host.Host.ToLowerInvariant() is not ("localhost" or "127.0.0.1" or "[::1]")
        || (origin.Length > 0 && !origin.Equals($"{request.Scheme}://{request.Host}", StringComparison.OrdinalIgnoreCase))
        || request.Headers["Sec-Fetch-Site"] == "cross-site")
    {
        await Error(403, "Local access only.").ExecuteAsync(ctx);
        return;
    }
    if ((HttpMethods.IsPost(request.Method) || HttpMethods.IsPut(request.Method)) && !request.HasJsonContentType())
    {
        await Error(415, "Use application/json.").ExecuteAsync(ctx);
        return;
    }
    await next();
});
app.UseResponseCompression();
app.UseStaticFiles();
Platform.Map(app);

app.MapGet("/api/events", (BoardStore db, IHostApplicationLifetime lifetime, CancellationToken token) =>
    Results.ServerSentEvents(Changes(db, lifetime, token)));

static async IAsyncEnumerable<string> Changes(BoardStore db, IHostApplicationLifetime lifetime,
    [EnumeratorCancellation] CancellationToken token)
{
    long revision = -1;
    var heartbeat = 0;
    using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(200));
    do
    {
        var current = db.Revision;
        if (revision != current || heartbeat++ >= 100)
        {
            revision = current;
            heartbeat = 0;
            yield return "refresh";
        }
    } while (!lifetime.ApplicationStopping.IsCancellationRequested && await timer.WaitForNextTickAsync(token));
}

var instance = Guid.NewGuid().ToString("N");
app.MapGet("/api/dashboard", async (HttpContext context, BoardStore db, Codex codex) =>
{
    var status = await codex.Status();
    // Read the revision before the snapshot. A concurrent change forces a fresh poll.
    var tag = $"W/\"{instance}-{db.Revision}-{status.GetHashCode():x}\"";
    context.Response.Headers.ETag = tag;
    if (context.Request.Headers.IfNoneMatch.Contains(tag))
        return Results.StatusCode(StatusCodes.Status304NotModified);
    return Results.Ok(new { codex = status, agents = db.Agents(), runs = db.Runs() });
});

app.MapGet("/api/agents/{id}", (string id, BoardStore db) =>
    db.GetAgent(id) is { } agent ? Results.Ok(agent) : Error(404, "Agent not found."));
app.MapGet("/api/runs/{id}", (string id, BoardStore db) =>
    db.GetRun(id) is { } run ? Results.Ok(run) : Error(404, "Run not found."));

app.MapPost("/api/agents", (NewAgent input, BoardStore db, Dispatcher dispatcher) =>
{
    lock (dispatcher.Gate) return SaveAgent(null, input, db);
});
app.MapPut("/api/agents/{id}", (string id, NewAgent input, BoardStore db, Dispatcher dispatcher) =>
{
    lock (dispatcher.Gate) return SaveAgent(id, input, db);
});

static IResult SaveAgent(string? id, NewAgent input, BoardStore db)
{
    if (id != null && (id == "xeno" || db.GetAgent(id) == null)) return Error(404, "Agent not found.");
    if (!Valid(input.Name, 40) || !Valid(input.Role, 80) || !Valid(input.Instructions, 4000)
        || !Regex.IsMatch(input.Color ?? "", @"\A#[0-9a-fA-F]{6}\z"))
        return Error(400, "Provide a name (1–40), role (1–80), instructions (1–4000), and #RRGGBB color.");
    var agent = new Agent(id ?? Guid.NewGuid().ToString("N"), input.Name.Trim(), input.Role.Trim(),
        input.Instructions.Trim(), input.Color!);
    if (agent.Name.Equals("XENO", StringComparison.OrdinalIgnoreCase))
        return Error(409, "XENO is reserved for the coordinator.");
    if (!db.SaveAgent(agent)) return Error(409, "An agent with this name already exists.");
    return id == null ? Results.Created($"/api/agents/{agent.Id}", agent) : Results.Ok(agent);
}

app.MapDelete("/api/agents/{id}", (string id, BoardStore db, Dispatcher dispatcher) =>
{
    lock (dispatcher.Gate)
    {
        if (id == "xeno" || db.GetAgent(id) == null) return Error(404, "Agent not found.");
        return db.DeleteAgent(id) ? Results.NoContent() : Error(409, "Cancel active runs first.");
    }
});

app.MapPost("/api/runs", async (NewRun input, BoardStore db, Codex codex, Dispatcher dispatcher) =>
{
    if (!Valid(input.AgentId, 128) || !Valid(input.Prompt, 8000) || input.Project == null
        || input.Model == null || input.Effort == null || input.Approval == null)
        return Error(400, "Choose an agent and enter a prompt (1–8000 characters).");
    if (input.Isolate)
    {
        var path = Platform.Canonical(input.Project.Length == 0 ? Platform.DefaultProject : input.Project);
        if (path == null || !await Platform.GitRoot(path, app.Lifetime.ApplicationStopping))
            return Error(400, "Choose a Git project root with a commit, or turn off Git worktree.");
    }
    var status = await codex.Status();
    lock (dispatcher.Gate)
    {
        var agent = db.GetAgent(input.AgentId);
        if (agent == null) return Error(404, "Agent not found.");
        if (!status.Available) return Error(503, status.Message);
        if (agent.Id == "xeno" && db.Agents().Count == 0) return Error(409, "Create a profile before delegating.");
        if (dispatcher.Full) return Error(429, "Queue full. Try again later.");
        var (normalized, error) = Platform.Validate(input, db);
        if (error != null) return Error(400, error);
        var run = dispatcher.Submit(agent, normalized);
        return Results.Created($"/api/runs/{run.Id}", run);
    }
});

foreach (var action in new[] { "pause", "resume" })
    app.MapPost("/api/runs/{id}/" + action, (string id, BoardStore db, Dispatcher dispatcher) =>
    {
        if (db.GetRun(id) == null) return Error(404, "Run not found.");
        return dispatcher.ChangePause(id, action == "pause") ? Results.NoContent()
            : Error(409, $"Cannot {action} this run in its current state.");
    });

app.MapPost("/api/runs/{id}/cancel", (string id, BoardStore db, Dispatcher dispatcher) =>
{
    if (db.GetRun(id) == null) return Error(404, "Run not found.");
    return dispatcher.Cancel(id) ? Results.NoContent() : Error(409, "Run is no longer active.");
});

app.MapDelete("/api/runs/{id}", (string id, BoardStore db) =>
{
    if (db.GetRun(id) == null) return Error(404, "Run not found.");
    return db.DeleteRun(id) ? Results.NoContent() : Error(409, "Cancel active runs and subtasks first.");
});

app.MapFallback("/api/{**path}", () => Error(404, "API route not found."));
app.MapFallbackToFile("index.html");
app.Run();

static bool Valid(string? text, int length) =>
    !string.IsNullOrWhiteSpace(text) && text.Length <= length && !text.Contains('\0');

static IResult Error(int status, string error) => Results.Json(new { error }, statusCode: status);
record NewAgent(string Name, string Role, string Instructions, string Color);
record NewRun(string AgentId, string Prompt, string Project = "", string Model = "", string Effort = "",
    bool Writable = false, bool Isolate = false, string Approval = "");

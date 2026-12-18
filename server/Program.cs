using System.Net;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using XenoBoard.Data;

if (Desktop.Enabled && !await Desktop.Start(args)) return;
var builder = WebApplication.CreateBuilder(new WebApplicationOptions {
    Args=Desktop.Enabled ? [] : args, ContentRootPath=Desktop.Enabled ? AppContext.BaseDirectory : null
});
if (Desktop.Enabled) Desktop.Configure(builder);
else if (string.IsNullOrEmpty(builder.Configuration["urls"]))
    builder.WebHost.UseUrls("http://localhost:5180");
builder.WebHost.ConfigureKestrel(options =>
{
    options.AddServerHeader = false;
    options.Limits.MaxRequestBodySize = 65536;
});
builder.Services.AddSingleton<BoardStore>();
builder.Services.AddSingleton<IAgentProvider, Codex>();
builder.Services.AddSingleton<IAgentProvider, ClaudeProvider>();
builder.Services.AddSingleton<IAgentProvider, GeminiProvider>();
builder.Services.AddSingleton<IAgentProvider, CopilotProvider>();
builder.Services.AddSingleton<IAgentProvider, KimiProvider>();
builder.Services.AddSingleton<IAgentProvider, OllamaProvider>();
builder.Services.AddSingleton<ProviderRegistry>();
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
if (Desktop.Enabled) Desktop.Map(app,args);
Platform.Map(app);
ProviderRegistry.Map(app);
Review.Map(app);
WorkspaceApi.Map(app);
McpApi.Map(app);
ExtensionApi.Map(app);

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
app.MapGet("/api/dashboard", async (HttpContext context, BoardStore db, ProviderRegistry providers) =>
{
    var status = await providers.Info("codex");
    // Read the revision before the snapshot. A concurrent change forces a fresh poll.
    var tag = $"W/\"{instance}-{db.Revision}-{status.GetHashCode():x}\"";
    context.Response.Headers.ETag = tag;
    if (context.Request.Headers.IfNoneMatch.Contains(tag))
        return Results.StatusCode(StatusCodes.Status304NotModified);
    return Results.Ok(new { codex = new { status.Available, status.Version, status.Message }, agents = db.Agents(), runs = db.Runs() });
});

app.MapGet("/api/agents/{id}", (string id, BoardStore db) =>
    db.GetAgent(id) is { } agent ? Results.Ok(agent) : Error(404, "Agent not found."));
app.MapGet("/api/runs/{id}", (string id, BoardStore db) =>
    db.GetRun(id) is { } run ? Results.Ok(run) : Error(404, "Run not found."));

app.MapPost("/api/agents", (NewAgent input, BoardStore db, Dispatcher dispatcher, ProviderRegistry providers, CancellationToken token) =>
    ValidateAndSaveAgent(null, input, db, dispatcher, providers, token));
app.MapPut("/api/agents/{id}", (string id, NewAgent input, BoardStore db, Dispatcher dispatcher, ProviderRegistry providers, CancellationToken token) =>
    ValidateAndSaveAgent(id, input, db, dispatcher, providers, token));

static async Task<IResult> ValidateAndSaveAgent(string? id, NewAgent input, BoardStore db,
    Dispatcher dispatcher, ProviderRegistry providers, CancellationToken token)
{
    if (providers.Has(input.Provider) && (input.Model != "" || input.Effort != ""))
    {
        var info = await providers.Info(input.Provider, token);
        if (ProviderRegistry.ModelIssue(info, input.Model, input.Effort) is string issue)
            return Error(400, issue);
    }
    lock (dispatcher.Gate) return SaveAgent(id, input, db, providers);
}

static IResult SaveAgent(string? id, NewAgent input, BoardStore db, ProviderRegistry providers)
{
    var prior = id == null ? null : db.GetAgent(id);
    if (id != null && (id == "xeno" || prior == null)) return Error(404, "Agent not found.");
    if (!Valid(input.Name, 40) || !Valid(input.Role, 80) || !Valid(input.Instructions, 4000)
        || !Regex.IsMatch(input.Color ?? "", @"\A#[0-9a-fA-F]{6}\z"))
        return Error(400, "Provide a name (1–40), role (1–80), instructions (1–4000), and #RRGGBB color.");
    if (!providers.Has(input.Provider) || input.Minutes is < 1 or > 240 ||
        input.Tools is not ("default" or "files") || input.Access is not ("ask" or "read-only") ||
        input.Avatar is not { Length: <= 64 } || input.Skills is not { Length: <= 4000 } ||
        input.Mcp == null ||
        input.Budget is <= 0 || input.Budget != null && input.Provider != "claude" ||
        input.Tools == "files" && input.Provider is not ("claude" or "ollama"))
        return Error(400, "Check the provider, model, tools, budget and execution limits.");
    if (input.Mcp != "" && (input.Tools == "files" || prior?.Mcp != input.Mcp))
        return Error(400, "Grant server access explicitly in MCP settings.");
    if (McpApi.Validate(input.Provider, input.Mcp) is string problem) return Error(400, problem);
    foreach (var field in new[]{input.Name, input.Role, input.Instructions, input.Skills, input.Avatar, input.Model})
        if (Secrets.Redact(field) != field) return Error(400, "Keep credentials out of profiles.");
    var canWrite = input.Access != "read-only" && providers.Get(input.Provider).SupportsWorkspaceWrite;
    var permission = input.DefaultPermission ?? (canWrite ? prior?.DefaultPermission : null) ?? "read-only";
    if (permission is not ("read-only" or "workspace-write")) return Error(400, "Choose a valid default permission.");
    if (permission == "workspace-write" && !canWrite)
        return Error(400, "Workspace-write is unavailable because this provider or profile is restricted to read-only.");
    var agent = new Agent(id ?? Guid.NewGuid().ToString("N"), input.Name.Trim(), input.Role.Trim(),
        input.Instructions.Trim(), input.Color!, input.Provider, input.Model, input.Effort,
        input.Avatar, input.Skills, input.Mcp, input.Tools, input.Access, input.Minutes, input.Budget, permission);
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

app.MapPost("/api/runs", async (NewRun input, BoardStore db, ProviderRegistry providers, Dispatcher dispatcher, CancellationToken token) =>
{
    if (!Valid(input.AgentId, 128) || !Valid(input.Prompt, 8000) || input.Project == null
        || input.Model == null || input.Effort == null || input.Approval == null || input.Provider == null ||
        input.TaskId == null || input.SessionId == null || input.DependsOn == null || Secrets.Redact(input.Prompt) != input.Prompt)
        return Error(400, "Choose an agent and enter a prompt (1–8000 characters).");
    if (input.Isolate)
    {
        var path = Platform.Canonical(input.Project.Length == 0 ? Platform.DefaultProject : input.Project);
        if (path == null || !await Platform.GitRoot(path, app.Lifetime.ApplicationStopping))
            return Error(400, "Choose a Git project root with a commit, or turn off Git worktree.");
    }
    var selected = db.GetAgent(input.AgentId);
    if (selected == null) return Error(404, "Agent not found.");
    var provider = input.Provider.Length == 0 ? selected.Provider : input.Provider;
    if (!providers.Has(provider) || selected.Id != "xeno" && selected.Provider != provider)
        return Error(400, "Use the profile's configured provider.");
    var roster = selected.Id == "xeno" ? db.Agents() : [];
    var rosterCheck = providers.InspectRoster(roster, token);
    var status = await providers.Info(provider, token);
    var runtimes = await rosterCheck;
    lock (dispatcher.Gate)
    {
        var agent = db.GetAgent(input.AgentId);
        if (agent == null) return Error(404, "Agent not found.");
        if (agent != selected) return Error(409, "Agent changed. Review the profile and retry.");
        if (!status.Available) return Error(503, input.Writable ? $"Workspace-write is unavailable. {status.Message}" : status.Message);
        if (agent.Id == "xeno" && !roster.SequenceEqual(db.Agents()))
            return Error(409, "The delegation roster changed. Review the profiles and retry.");
        if (agent.Id == "xeno" && roster.Count == 0) return Error(409, "Create a profile before delegating.");
        if (dispatcher.Full) return Error(429, "Queue full. Try again later.");
        var (normalized, error) = Platform.Normalize(input);
        if (error != null) return Error(400, error);
        normalized = normalized with {
            Provider = provider,
            Model = input.Model == "" ? agent.Model : input.Model,
            Effort = input.Model == "" && input.Effort == "" ? agent.Effort : input.Effort
        };
        if (providers.Check(status, agent, normalized) is string issue) return Error(400, issue);
        if (input.SessionId.Length > 0 &&
            (input.Isolate || agent.Id == "xeno" || !Guid.TryParseExact(input.SessionId, "D", out _) ||
             db.SessionRun(input.SessionId) is not Run prior || prior.AgentId != agent.Id ||
             prior.Provider != provider || prior.FinishedAt == null ||
             (prior.Worktree ?? prior.Project) != normalized.Project))
            return Error(400, "Resume the original provider session with the same profile and working directory.");
        if (input.DependsOn.Length > 0)
        {
            var ids = input.DependsOn.Split(',');
            if (ids.Length > 8 || ids.Distinct().Count() != ids.Length ||
                ids.Any(id => db.GetRun(id) is not Run source || source.Project != normalized.Project))
                return Error(400, "Choose up to eight distinct runs from the same project.");
        }
        if (agent.Id == "xeno")
        {
            if (input.Writable && !ProviderRegistry.CanDelegateWrite(roster, runtimes))
                return Error(400, "Workspace-write is unavailable because no available delegated profile can write to the workspace.");
            var guards = db.Guards(normalized.Project);
            if (guards.Depth == 0 || guards.Executions < 2)
                return Error(409, "Delegation disabled by the project limits.");
        }
        if (input.TaskId.Length > 0 && db.CheckTask(input.TaskId, normalized.Project, agent.Id,
            input.Prompt, input.Writable, input.Isolate, input.DependsOn) is string mismatch)
            return Error(409, mismatch);
        var (writeScope, approvalIssue) = Platform.CheckApproval(input, db);
        if (approvalIssue != null) return Error(400, approvalIssue);
        if (agent.Id == "xeno" && input.Writable && !roster.Any(a => writeScope.Contains(a.Id) &&
            ProviderRegistry.WriteIssue(runtimes[a.Provider], a) == null))
            return Error(400, "Workspace-write is unavailable for all approved delegates. Review the roster and approve a new run.");
        var run = dispatcher.Submit(agent, normalized, roster, runtimes, writeScope);
        if (input.TaskId.Length > 0) db.LinkTask(input.TaskId, run.Id);
        return Results.Created($"/api/runs/{run.Id}", run);
    }
});

app.MapPost("/api/runs/{id}/delivery", (string id, DeliveryConfirmation input, BoardStore db, Dispatcher dispatcher) =>
{
    lock (dispatcher.Gate)
    {
        if (db.GetRun(id) == null) return Error(404, "Run not found.");
        if (!input.Confirm) return Error(400, "Confirm that the project work was delivered.");
        return db.ConfirmDelivery(id) ? Results.Ok(db.GetRun(id))
            : Error(409, "Delivery requires a finished workspace-write run or a finished plan with all delegated work complete.");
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
try { await app.RunAsync(); }
catch (Exception e) when (Desktop.Enabled && e is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
{ Desktop.Error("Cannot start XenoBoard. Check the port, data directory permissions and other running instances."); }

static bool Valid(string? text, int length) =>
    !string.IsNullOrWhiteSpace(text) && text.Length <= length && !text.Contains('\0');

static IResult Error(int status, string error) => Results.Json(new { error }, statusCode: status);
record NewAgent(string Name, string Role, string Instructions, string Color,
    string Provider = "codex", string Model = "", string Effort = "", string Avatar = "", string Skills = "",
    string Mcp = "", string Tools = "default", string Access = "ask", int Minutes = 15, decimal? Budget = null,
    string? DefaultPermission = null);
record NewRun(string AgentId, string Prompt, string Project = "", string Model = "", string Effort = "",
    bool Writable = false, bool Isolate = false, string Approval = "", string Provider = "", string SessionId = "", string DependsOn = "", string TaskId = "",
    string[]? WriteAgentIds = null);
record DeliveryConfirmation(bool Confirm);

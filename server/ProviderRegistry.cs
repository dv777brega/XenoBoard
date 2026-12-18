using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.RegularExpressions;
using XenoBoard.Data;

sealed class ProviderRegistry(IEnumerable<IAgentProvider> adapters)
{
    readonly Dictionary<string, IAgentProvider> providers = adapters.ToDictionary(a => a.Id);
    readonly ConcurrentDictionary<string, (DateTime Expiry, Task<ProviderInfo> Value)> cache = new();
    readonly Lock gate = new();
    public IAgentProvider Get(string id) => providers[id];
    public bool Has(string? id) => id != null && providers.ContainsKey(id);
    public IEnumerable<string> Ids => providers.Keys;

    public async Task<Dictionary<string, ProviderInfo>> InspectRoster(IEnumerable<Agent> roster, CancellationToken token)
    {
        var statuses = await Task.WhenAll(roster.Select(a => a.Provider).Distinct().Select(id => Info(id, token)));
        return statuses.ToDictionary(info => info.Id);
    }

    public static string? WriteIssue(ProviderInfo info, Agent agent)
    {
        if (agent.Access == "read-only") return $"Workspace-write is unavailable because {agent.Name} is restricted to read-only in its profile.";
        if (info.Capabilities.Length > 0 && !info.Capabilities.Contains("write"))
            return $"Workspace-write is unavailable because {info.Name} supports read-only execution only.";
        if (!info.Available) return $"Workspace-write is unavailable because {info.Name} is unavailable. {info.Message}";
        if (!info.Capabilities.Contains("write")) return $"Workspace-write is unavailable because {info.Name} supports read-only execution only.";
        return null;
    }

    public static bool CanDelegateWrite(IEnumerable<Agent> roster, IReadOnlyDictionary<string, ProviderInfo> statuses) =>
        roster.Any(agent => WriteIssue(statuses[agent.Provider], agent) == null);

    readonly ConcurrentDictionary<string, (bool Verified, DateTime? Until)> health = new();
    public void Report(string provider, bool success, DateTime? limitedUntil) =>
        health.AddOrUpdate(provider, (success, limitedUntil), (_, old) => (old.Verified || success, limitedUntil));

    public async Task<ProviderInfo> Info(string id, CancellationToken token = default, bool refresh = false)
    {
        var result = await Cached(id, token, refresh);
        var state = health.GetValueOrDefault(id);
        var usage = id == "claude" ? ClaudeStream.Latest : null;
        var until = usage is {Status:"rejected"} && usage.Reset > DateTime.UtcNow ? usage.Reset : state.Until;
        return result with {
            Installer = !result.Installed && Desktop.Enabled ? Installation(id)?.Display : null,
            LiveVerified = state.Verified && result.Available,
            Preview = id is "copilot" or "gemini" or "kimi",
            RateLimitedUntil = until > DateTime.UtcNow ? until : null,
            Window = usage
        };
    }

    Task<ProviderInfo> Cached(string id, CancellationToken token = default, bool refresh = false)
    {
        lock (gate)
        {
            if (refresh || !cache.TryGetValue(id, out var entry) || entry.Expiry < DateTime.UtcNow)
            {
                entry = (DateTime.UtcNow.AddSeconds(30), Task.Run(async () =>
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
                    try { return await Get(id).Inspect(timeout.Token).WaitAsync(timeout.Token); }
                    catch (Exception)
                    {
                        return new ProviderInfo(id, id, false, "", null, false, "Provider health check failed.",
                            [], [], "", "", "");
                    }
                }));
                cache[id] = entry;
            }
            return entry.Value.WaitAsync(token);
        }
    }

    public string? Check(ProviderInfo info, Agent agent, NewRun input)
    {
        if (agent.Id != "xeno" && input.Writable && WriteIssue(info, agent) is string writeIssue) return writeIssue;
        if (!info.Available) return info.Message;
        if (!info.Capabilities.Contains("read")) return "The runtime has no safe read mode.";
        bool Supports(string name) => info.Capabilities.Contains(name);
        if (agent.Id == "xeno" && !Supports("coordinator")) return "This provider cannot coordinate tasks.";
        if (input.SessionId.Length > 0 && !Supports("resume")) return "Native continuation is unavailable.";
        if (agent.Budget != null && !Supports("budget")) return "Provider cannot enforce a spending limit.";
        if (agent.Tools == "files" && !Supports("files")) return "Provider cannot restrict tools to files.";
        if (McpApi.Validate(agent.Provider,agent.Mcp) is string problem) return problem;
        if (agent.Mcp.Length > 0 && (!Supports("mcp") || agent.Tools == "files"))
            return "This tool policy excludes MCP.";
        return ModelIssue(info, input.Model, input.Effort);
    }

    public static string? ModelIssue(ProviderInfo info, string? modelId, string? effort)
    {
        if (modelId == "" && effort == "")
            return info.Id == "ollama" ? "Choose a local tool-capable model." : null;
        if (!SafeModel(modelId)) return "Invalid model name.";
        var model = info.Models.FirstOrDefault(m => m.Id == modelId);
        if (model == null && info.Id is not ("copilot" or "kimi"))
            return $"Choose an available model for {info.Name}.";
        if (effort == null || effort != "" && model?.Efforts.Contains(effort) != true)
            return "Unsupported reasoning effort.";
        return null;
    }

    public static bool SafeModel(string? value) => value != null &&
        Regex.IsMatch(value, @"\A[a-zA-Z0-9][a-zA-Z0-9_:./@+-]{0,159}\z") && !value.Contains("..");

    record Installer(string Program,string[] Args)
    {
        public string Display => Path.GetFileName(Program)+" "+string.Join(" ", Args.Select(a=>a.Contains(' ') ? $"\"{a}\"" : a));
    }
    static Installer? Installation(string id)
    {
        if (OperatingSystem.IsWindows())
        {
            var package=id switch { "claude"=>"Anthropic.ClaudeCode","codex"=>"OpenAI.Codex","ollama"=>"Ollama.Ollama",_=>null };
            return package!=null && Tools.Find("winget") is string winget ?
                new(winget,["install","--source","winget","--exact","--id",package]) : null;
        }
        var npmPackage=id switch { "codex"=>"@openai/codex","gemini"=>"@google/gemini-cli",
            "copilot"=>"@github/copilot",_=>null };
        return npmPackage!=null && Tools.Find("npm") is string npm ?
            new(npm,["install","--global","--prefix",Path.Combine(Tools.Home,".local"),npmPackage]) : null;
    }

    record InstallApproval(string Command, bool Confirm);
    public static void Map(WebApplication app)
    {
        if (Desktop.Enabled)
            app.MapPost("/api/providers/{id}/install", (string id,InstallApproval approval) =>
            {
                if (!approval.Confirm || Installation(id) is not Installer installer || installer.Display!=approval.Command)
                    return Invalid("Review the current provider installation command first.");
                return Tools.OpenTerminal(installer.Program,installer.Args) ? Results.Accepted() :
                    Invalid("Unable to open a terminal. Follow the official provider instructions.");
            });
        app.MapGet("/api/providers", async (ProviderRegistry registry, CancellationToken token) =>
            await Task.WhenAll(registry.Ids.Select(id => registry.Info(id, token))));
        app.MapPost("/api/providers/{id}/test", async (string id, ProviderRegistry registry, CancellationToken token) =>
            !registry.Has(id) ? Invalid("Unknown provider.") : Results.Ok(await registry.Info(id, token, true)));
        app.MapPost("/api/providers/{id}/connect", async (string id, Credential input, ProviderRegistry registry, CancellationToken token) =>
        {
            if (!registry.Has(id) || !(await registry.Info(id, token)).SupportsKey ||
                input.Key is not { Length: >= 10 and <= 4096 } || input.Key.Any(c => c < 33 || c > 126))
                return Invalid("A valid provider API key is required.");
            if (!Secrets.Store(id, input.Key)) return Locked();
            registry.Reset(id);
            return Results.Ok(await registry.Info(id, token, true));
        });
        app.MapDelete("/api/providers/{id}/key", async (string id, ProviderRegistry registry, CancellationToken token) =>
        {
            if (!registry.Has(id) || !(await registry.Info(id, token)).SupportsKey) return Invalid("Unknown key.");
            if (!Secrets.Clear(id)) return Locked();
            registry.Reset(id);
            await registry.Info(id, token, true);
            return Results.NoContent();
        });
        app.MapPost("/api/providers/{id}/login", async (string id, ProviderRegistry registry, CancellationToken token) =>
        {
            if (!registry.Has(id) || !(await registry.Info(id, token)).Capabilities.Contains("login")
                || CliProvider.Resolve(id) is not string binary
                || !Tools.OpenTerminal(binary, id switch { "claude"=>["auth","login"], "gemini"=>[], _=>["login"] }))
                return Invalid("Use the documented native CLI sign-in on this computer.");
            registry.Reset(id);
            return Results.Accepted();
        });
        app.MapGet("/api/limits", (BoardStore db) => db.Limits());
        app.MapPut("/api/limits", (Concurrency limits, Dispatcher dispatcher, ProviderRegistry registry) =>
        {
            if (limits.Global is < 1 or > 16 || limits.Providers == null ||
                limits.Providers.Any(p => !registry.Has(p.Key) || p.Value is < 1 or > 16))
                return Invalid("Worker limits must be between 1 and 16.");
            dispatcher.SetLimits(limits);
            return Results.Ok(limits);
        });
    }

    void Reset(string id)
    {
        health.TryRemove(id, out _);
        if (id == "claude") ClaudeStream.Latest = null;
    }
    record Credential(string Key);
    static IResult Invalid(string error) => Results.BadRequest(new { error });
    static IResult Locked() => Results.Json(new { error = OperatingSystem.IsWindows() ? "Check Windows Credential Manager and the 1280 character limit." : "Unlock your desktop Secret Service keyring and try again." }, statusCode: 503);
}

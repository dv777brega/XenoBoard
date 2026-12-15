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

    public Task<ProviderInfo> Info(string id, CancellationToken token = default, bool refresh = false)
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
        if (!info.Available) return info.Message;
        if (!info.Capabilities.Contains("read")) return "The runtime has no safe read mode.";
        bool Supports(string name) => info.Capabilities.Contains(name);
        if (agent.Id == "xeno" && !Supports("coordinator")) return "This provider cannot coordinate tasks.";
        if (agent.Id != "xeno" && input.Writable && (agent.Access == "read-only" || !Supports("write")))
            return "Workspace write is disabled for this profile or runtime.";
        if (input.SessionId.Length > 0 && !Supports("resume")) return "Native continuation is unavailable.";
        if (agent.Budget != null && !Supports("budget")) return "Provider cannot enforce a spending limit.";
        if (agent.Tools == "files" && !Supports("files")) return "Provider cannot restrict tools to files.";
        if (agent.Mcp.Length > 0 && !Supports("mcp")) return "Custom MCP servers unavailable in this sandbox.";
        if (input.Model.Length == 0 && input.Effort.Length == 0)
            return info.Id == "ollama" ? "Choose a local tool-capable model." : null;
        if (!SafeModel(input.Model)) return "Invalid model name.";
        var model = info.Models.FirstOrDefault(m => m.Id == input.Model);
        if (model == null && info.Id is "codex" or "ollama") return "Choose an available model.";
        if (input.Effort != "" && model?.Efforts.Contains(input.Effort) != true)
            return "Unsupported reasoning effort.";
        return null;
    }

    public static bool SafeModel(string? value) => value != null &&
        Regex.IsMatch(value, @"\A[a-zA-Z0-9][a-zA-Z0-9_:./@+-]{0,159}\z") && !value.Contains("..");

    public static void Map(WebApplication app)
    {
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
            return Results.Ok(await registry.Info(id, token, true));
        });
        app.MapDelete("/api/providers/{id}/key", async (string id, ProviderRegistry registry, CancellationToken token) =>
        {
            if (!registry.Has(id) || !(await registry.Info(id, token)).SupportsKey) return Invalid("Unknown key.");
            if (!Secrets.Clear(id)) return Locked();
            await registry.Info(id, token, true);
            return Results.NoContent();
        });
        app.MapPost("/api/providers/{id}/login", async (string id, ProviderRegistry registry, CancellationToken token) =>
        {
            if (!registry.Has(id) || !(await registry.Info(id, token)).Capabilities.Contains("login")
                || CliProvider.Resolve(id) is not string binary || !File.Exists("/usr/bin/konsole"))
                return Invalid("Use the documented native CLI sign-in on this computer.");
            var start = new ProcessStartInfo("/usr/bin/konsole") { UseShellExecute = false,
                WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) };
            start.ArgumentList.Add("-e");
            start.ArgumentList.Add(binary);
            if (id == "claude") start.ArgumentList.Add("auth");
            if (id != "gemini") start.ArgumentList.Add("login");
            using var process = Process.Start(start);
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

    record Credential(string Key);
    static IResult Invalid(string error) => Results.BadRequest(new { error });
    static IResult Locked() => Results.Json(new { error = "Unlock your desktop Secret Service keyring and try again." }, statusCode: 503);
}

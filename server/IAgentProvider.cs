using System.Diagnostics;
using XenoBoard.Data;

record ProviderModel(string Id, string[] Efforts);
record ProviderInfo(string Id, string Name, bool Installed, string Version, bool? Authenticated,
    bool Available, string Message, ProviderModel[] Models, string[] Capabilities,
    string Docs, string Install, string Login, bool SupportsKey = false, bool HasKey = false,
    bool LiveVerified = false, DateTime? RateLimitedUntil = null, bool Preview = false,
    UsageWindow? Window = null, string? Installer = null);
record UsageWindow(string Type, string Status, double? Utilization, DateTime? Reset);
record ProviderProgress(string Output, string Terminal = "", long? InputTokens = null,
    long? CachedInputTokens = null, long? OutputTokens = null, string? SessionId = null, string Events = "[]",
    string? ReportedModel = null);
record ProviderSession(Agent Agent, Run Run, string Directory, Coordinator? Plan)
{
    public string[] PluginDirectories { get; init; } = [];
}
interface IAgentProvider
{
    string Id { get; }
    bool SupportsWorkspaceWrite { get; }
    Task<ProviderInfo> Inspect(CancellationToken token);
    ProviderSession CreateSession(Agent agent, Run run, string directory, Coordinator? plan)
        => new(agent, run, directory, plan);
    // Empty string on success. Prefix "429:" on a provider rate limit.
    Task<string> Execute(ProviderSession session, Action<Process?> attach,
        Action<ProviderProgress> publish, CancellationToken token);
}

// Bound the structured stream independently of the full terminal and conversation buffers.
sealed class ProviderEvents
{
    readonly Queue<object> recent = new();
    string? serialized;
    public void Add(string type, string name, string text, string? path = null)
    {
        static string Limit(string value, int size)
        {
            var clean = Secrets.Redact(value);
            return clean.Length <= size ? clean : clean[..size] + "…";
        }
        if (recent.Count >= 64) recent.Dequeue();
        recent.Enqueue(new { type, name = Limit(name,80), text = Limit(text,384), path = path == null ? null : Limit(path,256) });
        serialized = null;
    }
    public string Json => serialized ??= System.Text.Json.JsonSerializer.Serialize(recent);
}

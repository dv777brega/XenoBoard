using System.Diagnostics;
using XenoBoard.Data;

record ProviderModel(string Id, string[] Efforts);
record ProviderInfo(string Id, string Name, bool Installed, string Version, bool? Authenticated,
    bool Available, string Message, ProviderModel[] Models, string[] Capabilities,
    string Docs, string Install, string Login, bool SupportsKey = false, bool HasKey = false);
record ProviderProgress(string Output, string Terminal = "", long? InputTokens = null,
    long? CachedInputTokens = null, long? OutputTokens = null, string? SessionId = null);
record ProviderSession(Agent Agent, Run Run, string Directory, Coordinator? Plan);
interface IAgentProvider
{
    string Id { get; }
    Task<ProviderInfo> Inspect(CancellationToken token);
    ProviderSession CreateSession(Agent agent, Run run, string directory, Coordinator? plan)
        => new(agent, run, directory, plan);
    // Empty string on success. Prefix "429:" on a provider rate limit.
    Task<string> Execute(ProviderSession session, Action<Process?> attach,
        Action<ProviderProgress> publish, CancellationToken token);
}

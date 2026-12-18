using System.Text.Json;
using XenoBoard.Data;

sealed class Coordinator(IReadOnlyList<Agent> profiles, IReadOnlyDictionary<string, ProviderInfo> runtimes,
    IReadOnlyList<string> writeScope)
{
    // Assignments can narrow the approved scope. The planner cannot grant access.
    public string? WriteIssue(Agent agent) => ProviderRegistry.WriteIssue(runtimes[agent.Provider], agent) ??
        (writeScope.Contains(agent.Id) ? null : "Workspace-write was not approved for this delegated profile.");

    public string Request(string prompt) => $"""
        You are XENO, a read-only planning coordinator. Do not perform the work or launch tools or agents.
        Return only a JSON object with a tasks array. Each task has agentId, prompt, dependsOn and access.
        Choose one to four distinct profiles from the roster using exact IDs, one task per profile.
        Use workspace-write for assignments that must change the project, and only with a profile
        whose allowedAccess includes it. Use read-only for inspection, planning, and review.
        If no profile can edit, limit assignments to inspection and advice.
        Partition changes into disjoint files. Include the necessary user context in each prompt.
        Set dependsOn to an array of earlier agent IDs for work that needs their results or a code
        review. Use [] for independent tasks. Each dependent worker receives the public output of
        its predecessors, including references to any artifacts. Never ask for secrets or private reasoning.
        Roster: {JsonSerializer.Serialize(profiles.Select(a => new { id = a.Id, a.Name, a.Role, a.Provider,
            allowedAccess = WriteIssue(a) == null ? new[] { "read-only", "workspace-write" } : ["read-only"] }))}
        User request:
        {prompt}
        """;

    public string Schema => JsonSerializer.Serialize(new
    {
        type = "object",
        additionalProperties = false,
        required = new[] { "tasks" },
        properties = new
        {
            tasks = new
            {
                type = "array",
                items = new
                {
                    type = "object",
                    additionalProperties = false,
                    required = new[] { "agentId", "prompt", "dependsOn", "access" },
                    properties = new
                    {
                        agentId = new { type = "string", @enum = profiles.Select(a => a.Id) },
                        prompt = new { type = "string" },
                        dependsOn = new { type = "array", items = new {type = "string"} },
                        access = new { type = "string", @enum = new[] { "read-only", "workspace-write" } }
                    }
                }
            }
        }
    });

    record Assignment(string? AgentId, string? Prompt, string[]? DependsOn, string? Access);
    record Plan(Assignment?[]? Tasks);
    public sealed record TaskSpec(Agent Agent, string Prompt, string[] DependsOn, bool Writable);

    public List<TaskSpec>? Parse(string text)
    {
        try
        {
            var tasks = JsonSerializer.Deserialize<Plan>(text, JsonSerializerOptions.Web)?.Tasks;
            if (tasks == null || tasks.Length is < 1 or > 4) return null;
            var result = new List<TaskSpec>();
            var assigned = new HashSet<string>();
            foreach (var item in tasks)
            {
                var agent = profiles.FirstOrDefault(a => a.Id == item?.AgentId);
                var dependencies = item?.DependsOn ?? [];
                // Only backward edges are legal, which also rules out self-dependencies and cycles.
                if (agent == null || dependencies.Length > result.Count || !assigned.IsSupersetOf(dependencies)
                    || dependencies.Distinct().Count() != dependencies.Length || !assigned.Add(agent.Id)
                    || item?.Access is not ("read-only" or "workspace-write")
                    || string.IsNullOrWhiteSpace(item?.Prompt)
                    || item.Prompt.Length > 8000 || item.Prompt.Contains('\0')) return null;
                result.Add(new(agent, item.Prompt.Trim(), dependencies, item.Access == "workspace-write"));
            }
            return result;
        }
        catch (JsonException) { return null; }
    }
}

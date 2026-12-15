using System.Text.Json;
using XenoBoard.Data;

sealed class Coordinator(IReadOnlyList<Agent> profiles)
{
    // The planner can assign work and choose dependencies, never credentials or write permissions.
    public string Request(string prompt) => $"""
        You are XENO, a read-only planning coordinator. Do not perform the work or launch tools or agents.
        Return only a JSON object with a tasks array. Each task has agentId, prompt and dependsOn.
        Choose one to four distinct profiles from the roster using exact IDs, one task per profile.
        Partition changes into disjoint files. Include the necessary user context in each prompt.
        Set dependsOn to an array of earlier agent IDs for work that needs their results or a code
        review. Use [] for independent tasks. Each dependent worker receives the public output of
        its predecessors, including references to any artifacts. Never ask for secrets or private reasoning.
        Roster: {JsonSerializer.Serialize(profiles.Select(a => new { id = a.Id, a.Name, a.Role, a.Provider }))}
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
                    required = new[] { "agentId", "prompt", "dependsOn" },
                    properties = new
                    {
                        agentId = new { type = "string", @enum = profiles.Select(a => a.Id) },
                        prompt = new { type = "string" },
                        dependsOn = new { type = "array", items = new {type = "string"} }
                    }
                }
            }
        }
    });

    record Assignment(string? AgentId, string? Prompt, string[]? DependsOn);
    record Plan(Assignment?[]? Tasks);
    public sealed record TaskSpec(Agent Agent, string Prompt, string[] DependsOn);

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
                    || string.IsNullOrWhiteSpace(item?.Prompt)
                    || item.Prompt.Length > 8000 || item.Prompt.Contains('\0')) return null;
                result.Add(new(agent, item.Prompt.Trim(), dependencies));
            }
            return result;
        }
        catch (JsonException) { return null; }
    }
}

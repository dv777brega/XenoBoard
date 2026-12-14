using System.Text.Json;
using XenoBoard.Data;

sealed class Coordinator(IReadOnlyList<Agent> profiles)
{
    // Keep the server in charge of agent identities, project, permissions and fan-out.
    // The model only chooses a subset of this snapshot and assigns each a task.
    public string Request(string prompt) => $"""
        You are XENO, a read-only planning coordinator. Do not perform the work or launch tools or agents.
        Select one to four distinct profiles from the following JSON roster. Use their exact id.
        Assign self-contained tasks with necessary user context. Partition changes into disjoint files.
        Each worker receives only its task and its profile, with no other worker's output.
        Roster: {JsonSerializer.Serialize(profiles.Select(a => new { id = a.Id, a.Name, a.Role }))}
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
                    required = new[] { "agentId", "prompt" },
                    properties = new
                    {
                        agentId = new { type = "string", @enum = profiles.Select(a => a.Id) },
                        prompt = new { type = "string" }
                    }
                }
            }
        }
    });

    record Assignment(string? AgentId, string? Prompt);
    record Plan(Assignment?[]? Tasks);

    public List<(Agent Agent, string Prompt)>? Parse(string text)
    {
        try
        {
            var tasks = JsonSerializer.Deserialize<Plan>(text, JsonSerializerOptions.Web)?.Tasks;
            if (tasks == null || tasks.Length is < 1 or > 4) return null;
            var result = new List<(Agent Agent, string Prompt)>();
            foreach (var item in tasks)
            {
                var agent = profiles.FirstOrDefault(a => a.Id == item?.AgentId);
                if (agent == null || result.Any(r => r.Agent.Id == agent.Id)
                    || string.IsNullOrWhiteSpace(item?.Prompt)
                    || item.Prompt.Length > 8000 || item.Prompt.Contains('\0')) return null;
                result.Add((agent, item.Prompt.Trim()));
            }
            return result;
        }
        catch (JsonException) { return null; }
    }
}

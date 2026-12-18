using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using XenoBoard.Data;

// Only operator-defined HTTP servers. No executable paths, arguments, headers or credentials.
static class McpApi
{
    public sealed record Server(string Name, string Url, string[] Tools);
    sealed record Grant(string AgentId, string[] Names, string Digest, bool Confirm);
    sealed record Catalog(Server[] Servers, string Digest, string Error);
    static readonly Catalog Config = Load();
    public static Server[] Servers => Config.Servers;
    public static string GrantFor(Server server) => Encode([server.Name]);
    public static string Combine(string current, IEnumerable<string> grants)
    {
        var all = grants.Append(current).ToArray();
        if (all.Any(grant => Validate("claude",grant) != null))
            throw new InvalidDataException("The trusted MCP list changed. Review and reinstall the MCP extension.");
        var names = all.SelectMany(Names).Distinct().ToArray();
        if (names.Length > 8) throw new InvalidDataException("Select at most eight MCP servers.");
        return Encode(names);
    }

    static Catalog Load()
    {
        static bool SafeId(string? value) => value != null && Regex.IsMatch(value, @"\A[a-zA-Z][a-zA-Z0-9_-]{0,47}\z") && !value.Contains("__");
        static bool Valid(Server s) => s != null && SafeId(s.Name) &&
            s.Tools is {Length: > 0 and <= 16} && s.Tools.All(SafeId) &&
            s.Tools.Distinct().Count() == s.Tools.Length &&
            Uri.TryCreate(s.Url, UriKind.Absolute, out var uri) && uri.Port is > 1023 and <= 65535 &&
            Regex.IsMatch(s.Url, @"\Ahttp://127\.0\.0\.1:[0-9]{4,5}/[a-zA-Z0-9_/-]{0,100}\z");
        try
        {
            var raw = Environment.GetEnvironmentVariable("XENO_MCP_SERVERS") ?? "[]";
            var servers = JsonSerializer.Deserialize<Server[]>(raw, new JsonSerializerOptions(JsonSerializerDefaults.Web)
            { UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow });
            if (servers == null || servers.Length > 16 || !servers.All(Valid) ||
                servers.DistinctBy(s=>s.Name, StringComparer.OrdinalIgnoreCase).Count() != servers.Length)
                throw new JsonException();
            var digest = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(servers)));
            return new(servers,digest,"");
        }
        catch (JsonException) { return new([], "", "Invalid XENO_MCP_SERVERS configuration. All MCP access disabled."); }
    }

    static string Encode(string[] names) => names.Length == 0 ? "" : Config.Digest + ":" + string.Join(',', names.Order(StringComparer.Ordinal));
    static string[] Names(string encoded) => encoded.Split(':').Last().Split(',',StringSplitOptions.RemoveEmptyEntries);
    public static string? Validate(string provider, string? names)
    {
        if (names == "") return null;
        if (provider != "claude" || string.IsNullOrEmpty(names) || Config.Error != "")
            return "MCP requires an approved Claude Code profile.";
        var list = Names(names);
        return list.Length is > 0 and <= 8 && list.Distinct().Count() == list.Length &&
            list.All(name => Config.Servers.Any(s => s.Name == name)) && names == Encode(list)
            ? null : "MCP settings changed. Review the server list and approve again.";
    }

    public static string Configure(string encoded, List<string> args)
    {
        if (Validate("claude",encoded) != null) throw new InvalidOperationException("MCP grant invalid.");
        var selected = Config.Servers.Where(s=>Names(encoded).Contains(s.Name)).ToArray();
        if (selected.Length == 0)
        {
            args.AddRange(["--disallowedTools","mcp__*"]);
            return "";
        }
        var mcpServers = selected.ToDictionary(s=>s.Name, s=>new {type="http",url=s.Url});
        args.AddRange(["--mcp-config",JsonSerializer.Serialize(new {mcpServers})]);
        return "," + string.Join(',', selected.SelectMany(s=>s.Tools.Select(t=>$"mcp__{s.Name}__{t}")));
    }

    public static void Map(WebApplication app)
    {
        app.MapGet("/api/mcp", (BoardStore db) => Results.Ok(new {
            Config.Servers, Config.Digest, Config.Error,
            extensions=db.Extensions().Where(e=>e.Enabled && e.Package.Mcp!=null)
                .SelectMany(e=>e.Bindings.Select(b=>new {b.AgentId,e.Package.Name,valid=Validate("claude",e.Package.Mcp)==null}))
        }));
        app.MapPost("/api/mcp/grants", (Grant input, BoardStore db, Dispatcher dispatcher) =>
        {
            if (!input.Confirm || input.Names == null || input.Digest != Config.Digest ||
                input.Names.Length > 8 || input.Names.Any(n => !Config.Servers.Any(s=>s.Name==n)))
                return Results.BadRequest(new {error="Explicit confirmation of a current server list is required."});
            lock(dispatcher.Gate)
            {
                var agent = db.GetAgent(input.AgentId ?? "");
                if (agent is not {Provider:"claude"} || agent.Id == "xeno" || input.Names.Length > 0 && agent.Tools == "files")
                    return Results.BadRequest(new {error="Select a Claude profile with default tools to grant access."});
                var encoded = Encode(input.Names);
                if (Validate(agent.Provider,encoded) != null || !db.SaveAgent(agent with {Mcp=encoded}))
                    return Results.BadRequest(new {error="Invalid MCP grant."});
                // Revoke all also clears disabled bindings so a later enable cannot restore access.
                if (input.Names.Length==0)
                    foreach (var item in db.Extensions().Where(e=>e.Package.Mcp!=null && e.Bindings.Any(b=>b.AgentId==agent.Id)))
                        db.ChangeExtension(item,"unassign",item.Bindings.Where(b=>b.AgentId!=agent.Id).ToArray());
                return Results.Ok(new {agentId=agent.Id,names=input.Names});
            }
        });
    }
}

using System.Text.Json;

namespace XenoBoard.Data;

public record ExtensionBinding(string AgentId, string Project);
public record ExtensionRole(string Name, string Role, string Instructions, string Provider = "codex",
    string Model = "", string Effort = "", string Access = "ask", string DefaultPermission = "read-only");
public record ExtensionPackage(string Name, string Version, string Kind, string Provider, string Source,
    string Path, string Instructions, string[] Permissions, string[] Dependencies, string Manifest,
    string Commands, string? Hook = null, string? Mcp = null, ExtensionRole[]? Roles = null, string? Recommendations = null,
    string? Marketplace = null, string? Revision = null);
public record InstalledExtension(string Id, string Digest, ExtensionPackage Package, bool Enabled,
    string? Previous, ExtensionBinding[] Bindings);
public sealed partial class BoardStore
{
    const string UpgradeExtensions = """
        CREATE TABLE extensions(
            id TEXT PRIMARY KEY, digest TEXT NOT NULL, package TEXT NOT NULL,
            enabled INTEGER NOT NULL DEFAULT 0, previous TEXT, previous_digest TEXT,
            bindings TEXT NOT NULL DEFAULT '[]'
        );
        PRAGMA user_version=7;
        """;

    public List<InstalledExtension> Extensions() => Query("""
        SELECT id,digest,package,enabled,previous_digest,bindings FROM extensions ORDER BY rowid
        """, r => new InstalledExtension(r.GetString(0),r.GetString(1),
            JsonSerializer.Deserialize<ExtensionPackage>(r.GetString(2))!,r.GetBoolean(3),
            r.IsDBNull(4) ? null : r.GetString(4),JsonSerializer.Deserialize<ExtensionBinding[]>(r.GetString(5))!));

    public bool InstallExtension(string id, string digest, ExtensionPackage package, string? expected)
    {
        var json = JsonSerializer.Serialize(package);
        if (expected == null)
            return Execute("INSERT OR IGNORE INTO extensions(id,digest,package) VALUES($id,$digest,$json)",
                ("$id",id),("$digest",digest),("$json",json));
        return Execute("""
            UPDATE extensions SET previous=package,previous_digest=digest,package=$json,digest=$digest,enabled=0
            WHERE id=$id AND digest=$expected AND digest<>$digest
            """,("$id",id),("$digest",digest),("$json",json),("$expected",expected));
    }
    public bool ChangeExtension(InstalledExtension item, string action, ExtensionBinding[] bindings) =>
        action switch {
            "remove" => Execute("DELETE FROM extensions WHERE id=$id",("$id",item.Id)),
            "rollback" => Execute("""
                UPDATE extensions SET package=previous,digest=previous_digest,previous=NULL,previous_digest=NULL,enabled=0
                WHERE id=$id AND previous IS NOT NULL
                """,("$id",item.Id)),
            "enable" or "disable" => Execute("UPDATE extensions SET enabled=$on WHERE id=$id",
                ("$on",action=="enable"),("$id",item.Id)),
            "assign" or "unassign" => Execute("UPDATE extensions SET bindings=$bindings WHERE id=$id",
                ("$bindings",JsonSerializer.Serialize(bindings)),("$id",item.Id)),
            _ => false
        };

    public InstalledExtension[] Assigned(string agentId, string project) =>
        Extensions().Where(e => e.Enabled && e.Bindings.Any(b =>
            (b.AgentId == "" || b.AgentId == agentId) && (b.Project == "" || b.Project == project))).ToArray();

    public string ExtensionState(string project, string agentId) =>
        string.Join(',', Extensions().Where(e => e.Enabled && e.Bindings.Any(b =>
            (agentId == "xeno" || b.AgentId == "" || b.AgentId == agentId) && (b.Project == "" || b.Project == project)))
            .Select(e => e.Digest + JsonSerializer.Serialize(e.Bindings.Where(b =>
                (agentId == "xeno" || b.AgentId == "" || b.AgentId == agentId) && (b.Project == "" || b.Project == project)))));
}

using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using XenoBoard.Data;

record ExtensionRequest(string Source, string Path = "", string Provider = "portable", string? Skill = null,
    string? Digest = null, bool Confirm = false, string? Expected = null, bool TrustHook = false);
record ExtensionPreview(string Id, string Digest, ExtensionPackage Package);
record MarketEntry(string Name, string Source, string Path, string Marketplace, string? Revision=null, bool Unsupported=false);

static class ExtensionSource
{
    static readonly HttpClient Github = new(new HttpClientHandler { AllowAutoRedirect=false, UseCookies=false })
        { Timeout=TimeSpan.FromSeconds(25), MaxResponseContentBufferSize=48*1024*1024 };
    static readonly Regex Repo = new(@"\Ahttps://github\.com/([a-zA-Z0-9_-]+)/([a-zA-Z0-9_.-]+)\z");
    static readonly Regex Part = new(@"\A[a-zA-Z0-9_.-]{1,120}\z");
    static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    static bool Safe(string path) => path.Length <= 512 && path.Split('/').All(p => p is not ("." or "..") && Part.IsMatch(p));
    static string Repository(string url)
    {
        var match = Repo.Match(url);
        if (!match.Success || !Safe(match.Groups[2].Value)) throw new InvalidDataException("Use a public https://github.com/owner/repo URL.");
        return match.Groups[1].Value + "/" + match.Groups[2].Value;
    }

    static string Clean(string text)
    {
        if (text.Length > 64000 || text.Any(c=>char.IsControl(c) && c is not ('\n' or '\r' or '\t'))
            || text.Contains("PRIVATE KEY-----",StringComparison.Ordinal))
            throw new InvalidDataException("Remove credentials, binary data or oversized content before importing.");
        return Secrets.Redact(text);
    }

    static string Read(Stream stream, long size)
    {
        if (size is <= 0 or > 65536) throw new InvalidDataException("Extension documents must be 1–65536 bytes each.");
        var bytes = new byte[size];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1) throw new InvalidDataException("Document size changed during inspection.");
        return Clean(new UTF8Encoding(false,true).GetString(bytes).TrimStart('\uFEFF'));
    }

    // Read a bounded set of documents only. Archive entries are never extracted or executed.
    static async Task<Dictionary<string,string>> Files(string source, string path, CancellationToken token, string? revision=null)
    {
        if (path != "" && !Safe(path)) throw new InvalidDataException("Invalid extension subdirectory.");
        var files = new Dictionary<string,string>();
        string[] known = ["SKILL.md",".codex-plugin/plugin.json",".claude-plugin/plugin.json","plugin.json",
            "gemini-extension.json","xenoboard.json","team.json","agent.json",".mcp.json","hooks/hooks.json",
            "hooks/claude-codex-hooks.json","package.json","requirements.txt","pyproject.toml","GEMINI.md"];
        bool Wanted(string key) => known.Contains(key) || Regex.IsMatch(key,@"\Askills/[a-zA-Z0-9_.-]+/SKILL\.md\z");
        void Add(string key,Stream data,long size)
        {
            using (data)
            {
                if (files.Count >= 80 || !files.TryAdd(key,Read(data,size)))
                    throw new InvalidDataException("Duplicate document or too many skills. Select one skill folder.");
            }
        }
        if (source.StartsWith("https://",StringComparison.Ordinal))
        {
            var repo = Repository(source);
            var archive = await Github.GetByteArrayAsync($"https://codeload.github.com/{repo}/zip/{revision ?? "HEAD"}",token);
            using var zip = new ZipArchive(new MemoryStream(archive));
            if (zip.Entries.Count > 30000) throw new InvalidDataException("Repository too large. Select a local folder.");
            var prefix = path == "" ? "" : path + "/";
            foreach (var entry in zip.Entries)
            {
                var name = entry.FullName;
                var key = name[(name.IndexOf('/')+1)..];
                if (!key.StartsWith(prefix,StringComparison.Ordinal)) continue;
                key = key[prefix.Length..];
                if (!Wanted(key)) continue;
                if (!Safe(key) || ((entry.ExternalAttributes >> 16) & 0xf000) == 0xa000)
                    throw new InvalidDataException("Unsafe archive path or symlink.");
                Add(key,entry.Open(),entry.Length);
            }
        }
        else
        {
            var root = Path.TrimEndingDirectorySeparator(Path.Combine(source,path.Replace('/',Path.DirectorySeparatorChar)));
            if (!Path.IsPathFullyQualified(root) || root.Any(char.IsControl) || root==Path.GetPathRoot(root) ||
                Platform.Canonical(root) != Path.GetFullPath(root))
                throw new InvalidDataException("Choose an existing absolute extension folder without symlinks.");
            var keys = known.AsEnumerable();
            var skills = Path.Combine(root,"skills");
            if (Directory.Exists(skills) && Platform.Canonical(skills)==skills)
                keys = keys.Concat(Directory.EnumerateDirectories(skills).Select(d => "skills/"+Path.GetFileName(d)+"/SKILL.md"));
            foreach (var key in keys)
            {
                var file = Path.Combine(root,key.Replace('/',Path.DirectorySeparatorChar));
                if (!File.Exists(file)) continue;
                var parent = Path.GetDirectoryName(file)!;
                if (!Safe(key) || Platform.Canonical(parent) != parent || new FileInfo(file).LinkTarget != null)
                    throw new InvalidDataException("Symlinked extension documents are unsupported.");
                var size = new FileInfo(file).Length;
                if (size <= 0) throw new InvalidDataException("Empty or special file.");
                Add(key,File.OpenRead(file),size);
            }
        }
        return files;
    }

    static string? Value(JsonElement el,string key) =>
        el.ValueKind==JsonValueKind.Object && el.TryGetProperty(key,out var child) && child.ValueKind==JsonValueKind.String
            ? child.GetString() : null;
    static JsonElement Parse(string text)
    {
        var item = JsonSerializer.Deserialize<JsonElement>(text);
        if (item.ValueKind!=JsonValueKind.Object) throw new InvalidDataException("Expected a JSON object.");
        static void Validate(JsonElement el)
        {
            if (el.ValueKind==JsonValueKind.Array)
                foreach (var child in el.EnumerateArray()) Validate(child);
            if (el.ValueKind!=JsonValueKind.Object) return;
            var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in el.EnumerateObject())
            {
                if (!keys.Add(property.Name)) throw new InvalidDataException("Duplicate manifest field.");
                if (Regex.IsMatch(property.Name,@"(?i)^(authorization|password|token|secret|api[-_]?key|access[-_]?token|client[-_]?secret)$")
                    && property.Value.ValueKind==JsonValueKind.String)
                    throw new InvalidDataException("Remove credentials from the manifest before import.");
                Validate(property.Value);
            }
        }
        Validate(item);
        return item;
    }

    public static async Task<List<MarketEntry>> Marketplace(string provider,CancellationToken token)
    {
        var (repo,path) = provider switch {
            "codex" => ("openai/plugins",".agents/plugins/marketplace.json"),
            "claude" => ("anthropics/claude-plugins-official",".claude-plugin/marketplace.json"),
            _ => throw new InvalidDataException("Unsupported marketplace.")
        };
        var manifest = JsonSerializer.Deserialize<JsonElement>(
            await Github.GetStringAsync($"https://raw.githubusercontent.com/{repo}/main/{path}",token));
        var items = new List<MarketEntry>();
        foreach (var item in manifest.GetProperty("plugins").EnumerateArray())
        {
            if (item.EnumerateObject().Count(p=>p.Name=="source")!=1 || item.EnumerateObject().Count(p=>p.Name=="name")!=1) continue;
            if (Value(item,"name") is not string name || !item.TryGetProperty("source",out var source)) continue;
            var key = $"market:{provider}/{name}";
            var type = Value(source,"source");
            var local = source.ValueKind==JsonValueKind.String ? source.GetString() : Value(source,"path");
            if (local?.StartsWith("./")==true && Safe(local[2..]) &&
                (source.ValueKind==JsonValueKind.String || type=="local"))
                items.Add(new(name,"https://github.com/"+repo,local[2..],key));
            else if (type is "url" or "git-subdir" && Value(source,"url") is string url &&
                Repo.IsMatch(url) && (type=="url" || local!=null && Safe(local)) &&
                (!source.TryGetProperty("sha",out _) && !source.TryGetProperty("ref",out _) ||
                    Regex.IsMatch(Value(source,"sha") ?? "",@"\A[a-fA-F0-9]{40}\z")) &&
                source.EnumerateObject().GroupBy(p=>p.Name).All(g=>g.Count()==1))
                items.Add(new(name,url.EndsWith(".git") ? url[..^4] : url,type=="url" ? "" : local!,key,Value(source,"sha")));
            else items.Add(new(name,"https://github.com/"+repo,"",key,Unsupported:true));
        }
        return items;
    }

    public static async Task<ExtensionPreview> Inspect(ExtensionRequest request,CancellationToken token)
    {
        var (source,path,provider) = (request.Source,request.Path,request.Provider);
        if (string.IsNullOrWhiteSpace(source) || source.Length>1024 || path==null ||
            provider!="portable" && ExtensionRuntime.Commands(provider)==null)
            throw new InvalidDataException("Invalid extension source or runtime.");
        ExtensionPackage package;
        if (request.Skill!=null)
        {
            if (source=="upload:SKILL.md" && path=="")
                package = InspectFiles(new(){{"SKILL.md",Clean(request.Skill)}},source,path,provider);
            else if (source=="upload:team.json" && path=="" && provider=="portable")
            {
                var raw = Clean(request.Skill);
                package = Custom(Parse(raw),raw,source,path);
                if (package.Roles==null) throw new InvalidDataException("Expected a team preset.");
            }
            else throw new InvalidDataException("Invalid upload.");
        }
        else if (source.StartsWith("market:",StringComparison.Ordinal))
        {
            var entries = await Marketplace(source[7..].Split('/')[0],token);
            var entry = entries.SingleOrDefault(e=>e.Marketplace==source);
            if (entry==null || entry.Unsupported || path!="")
                throw new InvalidDataException("Unsupported or unavailable marketplace source.");
            var files = await Files(entry.Source,entry.Path,token,entry.Revision);
            package = InspectFiles(files,entry.Source,entry.Path,provider) with { Marketplace=source, Revision=entry.Revision };
        }
        else if (source.StartsWith("mcp:",StringComparison.Ordinal))
        {
            if (path!="") throw new InvalidDataException("Unexpected endpoint subdirectory.");
            var server = McpApi.Servers.FirstOrDefault(s=>s.Name==source[4..])
                ?? throw new InvalidDataException("Configure this server on the trusted MCP list first.");
            package = Mcp(server,source,path);
        }
        else
        {
            var files = await Files(source,path,token);
            package = InspectFiles(files,source,path,provider);
        }
        var id = Hash(JsonSerializer.Serialize(new {source,path,package.Provider,upload=request.Skill!=null ? package.Name : ""}));
        return new(id,Hash(JsonSerializer.Serialize(package)),package);
    }

    static ExtensionPackage Mcp(McpApi.Server server,string source,string path) =>
        new(server.Name,"HTTP","MCP","claude",source,path,"",
            ["Network access to "+server.Url,"Allowed tools: "+string.Join(", ",server.Tools)],
            ["Running operator-approved HTTP server"],JsonSerializer.Serialize(server),
            "Claude Code --strict-mcp-config --mcp-config <approved HTTP server>",Mcp:McpApi.GrantFor(server));

    static ExtensionPackage InspectFiles(Dictionary<string,string> files,string source,string path,string provider)
    {
        foreach (var key in new[]{"agent.json","team.json","xenoboard.json"})
            if (files.TryGetValue(key,out var custom)) return Custom(Parse(custom),custom,source,path);
        var manifests = new Dictionary<string,string> {
            ["codex"]=".codex-plugin/plugin.json",["claude"]=".claude-plugin/plugin.json",
            ["gemini"]="gemini-extension.json",["copilot"]="plugin.json"
        };
        var manifest = files.GetValueOrDefault(manifests.GetValueOrDefault(provider,"")) ??
            manifests.Values.Select(k=>files.GetValueOrDefault(k)).FirstOrDefault(v=>v!=null);
        var data = Parse(manifest ?? "{}");
        var name = Value(data,"name");
        if (manifest!=null && (name==null || !Part.IsMatch(name) || name is "." or ".."))
            throw new InvalidDataException("Invalid plugin manifest name.");
        var skills = files.Where(f=>f.Key.EndsWith("SKILL.md",StringComparison.Ordinal))
            .OrderBy(f=>f.Key,StringComparer.Ordinal).ToArray();
        if (skills.Length==0 && files.TryGetValue(".mcp.json",out var mcp))
        {
            var definition = Parse(mcp).GetProperty("mcpServers").EnumerateObject().Single();
            var trusted = McpApi.Servers.FirstOrDefault(s=>s.Name==definition.Name && s.Url==Value(definition.Value,"url"));
            if (trusted==null || definition.Value.EnumerateObject().Any(p=>p.Name is not ("url" or "type")))
                throw new InvalidDataException("Only a single trusted HTTP MCP endpoint without commands or headers is supported.");
            return Mcp(trusted,source,path);
        }
        if (skills.Length==0 && files.TryGetValue("GEMINI.md",out var gemini) && name!=null)
            skills = [new("GEMINI.md",gemini)];
        if (skills.Length==0) throw new InvalidDataException("No supported skills, agent, preset, hooks or trusted HTTP MCP manifest found.");
        var instructions = new StringBuilder();
        var permissions = new List<string>{"Task instructions only. Agent sandbox and approval policy apply."};
        foreach (var skill in skills)
        {
            var text = skill.Value.Replace("\r\n","\n").Trim();
            if (text.Length==0) throw new InvalidDataException("Empty skill.");
            if (text.StartsWith("---\n"))
            {
                var end = text.IndexOf("\n---\n",StringComparison.Ordinal);
                if (end<4 || text[(end+5)..].Trim().Length==0) throw new InvalidDataException("Malformed skill front matter.");
                var match = Regex.Match(text[..end],@"(?m)^name:[ \t]*['""]?([a-zA-Z0-9_-]+)");
                if (match.Success) name ??= match.Groups[1].Value;
                foreach (Match declaration in Regex.Matches(text[..end],@"(?m)^(?:allowed-tools|tools|permissions|hooks):.*$"))
                    permissions.Add(skill.Key+" requests "+declaration.Value+" (no tools or hooks granted)");
            }
            instructions.AppendLine("## "+skill.Key).AppendLine(text);
        }
        if (instructions.Length>320000) throw new InvalidDataException("Skill set too large. Select a specific skill directory.");
        if (data.TryGetProperty("hooks",out _) || files.Keys.Any(k=>k.StartsWith("hooks/")))
            permissions.Add("Executable provider hooks excluded. Review the hook declarations below.");
        if (data.TryGetProperty("mcpServers",out _) || files.ContainsKey(".mcp.json"))
            permissions.Add("Bundled MCP servers excluded. Connect approved endpoints separately.");
        var dependencies = new List<string>();
        if (files.TryGetValue("package.json",out var npm))
        {
            var pkg = Parse(npm);
            foreach (var field in new[]{"dependencies","peerDependencies","optionalDependencies","scripts"})
                if (pkg.TryGetProperty(field,out var entries))
                    dependencies.Add(field+": "+string.Join(", ",entries.EnumerateObject().Select(p=>p.Name)));
        }
        foreach (var file in new[]{"requirements.txt","pyproject.toml"})
            if (files.TryGetValue(file,out var body)) dependencies.Add(file+" (excluded) "+body);
        var declarations = files.Where(f=>f.Value==manifest || f.Key.StartsWith("hooks/") || f.Key==".mcp.json").ToArray();
        foreach (var file in declarations) Parse(file.Value);
        var preview = string.Join("\n",declarations
            .OrderBy(f=>f.Key,StringComparer.Ordinal).Select(f=>f.Key+"\n"+f.Value));
        return new(name ?? "Custom skill",Value(data,"version") ?? "snapshot",
            manifest!=null || provider!="portable" ? "Plugin" : "Skill",provider,source,path,
            provider=="portable" ? instructions.ToString() : ExtensionRuntime.SkillDocument("reviewed",instructions.ToString()),
            permissions.ToArray(),dependencies.ToArray(),preview,
            ExtensionRuntime.Commands(provider) ?? "Store reviewed Markdown in SQLite. No shell commands.");
    }

    static ExtensionPackage Custom(JsonElement data,string raw,string source,string path)
    {
        if (Value(data,"beforeTask") is string hook)
        {
            if (hook.Length is <1 or >8192 || data.EnumerateObject().Any(p=>p.Name is not ("beforeTask" or "name" or "version")))
                throw new InvalidDataException("Expected a standalone beforeTask script of at most 8192 characters.");
            return new(Value(data,"name") ?? "Task hook",Value(data,"version") ?? "snapshot","Hook","portable",
                source,path,"",["Execute isolated JavaScript before a task. Its output becomes instructions.",
                "No project mount, credentials, task prompt or network."],["Linux Bubblewrap","Node with --permission","prlimit"],
                raw,ExtensionHook.Preview,Hook:hook);
        }
        var roles = data.TryGetProperty("roles",out var list) ? list.Deserialize<ExtensionRole[]>(JsonSerializerOptions.Web)
            : [data.Deserialize<ExtensionRole>(JsonSerializerOptions.Web)!];
        if (roles==null || roles.Length is <1 or >12 || roles.Any(r=>r==null || string.IsNullOrWhiteSpace(r.Name) ||
            r.Name.Length>40 || string.IsNullOrWhiteSpace(r.Role) || r.Role.Length>80 || string.IsNullOrWhiteSpace(r.Instructions) ||
            r.Instructions.Length>4000 || r.Access is not ("ask" or "read-only") || r.DefaultPermission is not ("read-only" or "workspace-write")))
            throw new InvalidDataException("Provide a profile or roles with a name, role and instructions.");
        return new(Value(data,"name") ?? "Custom team",Value(data,"version") ?? "snapshot",data.TryGetProperty("roles",out _)?"Team":"Agent",
            "portable",source,path,"",["Create editable profiles individually. No MCP grants."],[],raw,
            "Store template in SQLite. Saving a profile requires a separate action.",Roles:roles,Recommendations:Value(data,"recommendations"));
    }
}

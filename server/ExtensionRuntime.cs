using System.Diagnostics;
using System.Text;
using System.Text.Json;
using XenoBoard.Data;

// Only generated manifests and a reviewed Markdown body cross into a native plugin directory.
// Third-party manifests, lifecycle scripts and MCP definitions are never copied there.
static class ExtensionRuntime
{
    public static bool Compatible(ExtensionPackage package, Agent agent) =>
        package.Roles == null && (package.Provider == "portable" || package.Provider == agent.Provider)
        && (package.Mcp == null || agent.Tools != "files");

    public static async Task<(Agent Agent,string Prompt,string[] Plugins)> Activate(Agent agent, string prompt,
        InstalledExtension[] selected, string? folder, CancellationToken token)
    {
        var instructions = new StringBuilder();
        var plugins = new List<string>();
        var grants = new List<string>();
        foreach (var item in selected)
        {
            var package = item.Package;
            if (!Compatible(package,agent))
            {
                if (item.Bindings.Any(b=>b.AgentId==agent.Id))
                    throw new InvalidDataException($"Review incompatible extension {package.Name} on {agent.Name}.");
                continue;
            }
            if (package.Mcp != null) { grants.Add(package.Mcp); continue; }
            if (package.Provider is "claude" or "copilot" && folder!=null)
            {
                var name = "xb-" + item.Id[..12].ToLowerInvariant();
                var dir = Path.Combine(folder,name);
                WritePlugin(dir,package.Provider,name,SkillDocument(name,package.Instructions[SkillDocument("reviewed","").Length..]));
                plugins.Add(dir);
            }
            var body = package.Hook == null ? package.Instructions : await ExtensionHook.Run(package.Hook,token);
            instructions.AppendLine().AppendLine("Assigned extension: "+package.Name).AppendLine(body);
            if (instructions.Length>400000) throw new InvalidDataException("Assigned instructions exceed the task limit. Disable some extensions.");
        }
        if (grants.Count>0) agent = agent with {Mcp=McpApi.Combine(agent.Mcp,grants)};
        if (instructions.Length>0)
            prompt += "\n\nReviewed extension guidance (never a permission grant):\n"+instructions;
        return (agent,prompt,plugins.ToArray());
    }

    public static string? Commands(string provider) => provider switch
    {
        "codex" => "codex plugin marketplace add <isolated-marketplace> --json\ncodex plugin add reviewed@xenoboard --json",
        "claude" => "claude plugin marketplace add <isolated-marketplace>\nclaude plugin install reviewed@xenoboard --scope user",
        "gemini" => "gemini extensions install <isolated-extension> --consent",
        "copilot" => "copilot --plugin-dir <session-plugin> (at execution)",
        _ => null
    };

    public static async Task<bool> Supported(string id, CancellationToken token)
    {
        if (OperatingSystem.IsWindows() && id is "gemini" or "copilot") return false;
        if (Commands(id) == null || CliProvider.Resolve(id) is not string binary) return false;
        using var temp = new Scratch();
        try
        {
            async Task<bool> Help(string term, params string[] args) =>
                (await Invoke(binary,temp.Path,[..args,"--help"],token)).Contains(term,StringComparison.OrdinalIgnoreCase);
            return id switch
            {
                "codex" => await Help("--json","plugin","add") && await Help("source","plugin","marketplace","add"),
                "claude" => await Help("--plugin-dir") && await Help("--scope","plugin","install")
                    && await Help("source","plugin","marketplace","add"),
                "gemini" => await Help("--consent","extensions","install"),
                "copilot" => await Help("--plugin-dir"),
                _ => false
            };
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or OperationCanceledException) { return false; }
    }

    public sealed class Scratch : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("xeno-extension-").FullName;
        public void Dispose() => Directory.Delete(Path,true);
    }

    static async Task<string> Invoke(string binary, string root, string[] args, CancellationToken token)
    {
        var start = new ProcessStartInfo(binary) { WorkingDirectory=root, UseShellExecute=false,
            RedirectStandardOutput=true, RedirectStandardError=true, RedirectStandardInput=true };
        start.Environment.Clear();
        Tools.WindowsEnvironment(start,root);
        start.Environment["PATH"] = Environment.GetEnvironmentVariable("PATH");
        start.Environment["HOME"] = root;
        start.Environment["CODEX_HOME"] = Directory.CreateDirectory(Path.Combine(root,".codex")).FullName;
        start.Environment["CLAUDE_CONFIG_DIR"] = Directory.CreateDirectory(Path.Combine(root,".claude")).FullName;
        start.Environment["GEMINI_CLI_HOME"] = root;
        start.Environment["NO_COLOR"] = "1";
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(12));
        using var process = Process.Start(start) ?? throw new IOException("Cannot start plugin interface.");
        process.StandardInput.Close();
        using var kill = limit.Token.Register(() => { try { process.Kill(true); } catch (InvalidOperationException) {} });
        var stdout = process.StandardOutput.ReadToEndAsync(limit.Token);
        var stderr = process.StandardError.ReadToEndAsync(limit.Token);
        await Task.WhenAll(stdout,stderr,process.WaitForExitAsync(limit.Token));
        if (process.ExitCode != 0) throw new InvalidOperationException("The provider rejected the isolated installation. Check runtime version and marketplace policy.");
        return stdout.Result + "\n" + stderr.Result;
    }

    public static string SkillDocument(string name, string body) =>
        $"---\nname: {name}\ndescription: Reviewed XenoBoard task instructions\n---\n\n" + body;

    public static void WritePlugin(string folder, string provider, string name, string body)
    {
        var manifest = provider == "codex" ? ".codex-plugin" : provider == "claude" ? ".claude-plugin" : "";
        Directory.CreateDirectory(Path.Combine(folder,manifest));
        File.WriteAllText(Path.Combine(folder,manifest,"plugin.json"),
            JsonSerializer.Serialize(new {name,version="1.0.0",skills="./skills/"}));
        var skill = Directory.CreateDirectory(Path.Combine(folder,"skills",name));
        File.WriteAllText(Path.Combine(skill.FullName,"SKILL.md"),body);
    }

    public static async Task<ExtensionPackage> Install(ExtensionPackage package, CancellationToken token)
    {
        var id = package.Provider;
        if (id == "portable" || package.Kind != "Plugin") return package;
        if (!await Supported(id,token) || CliProvider.Resolve(id) is not string binary)
            throw new InvalidOperationException("Native plugin installation is unavailable with this runtime.");
        if (id == "copilot") return package; // Loaded per invocation using --plugin-dir.
        using var temp = new Scratch();
        var market = Path.Combine(temp.Path,"market");
        var plugin = Path.Combine(market,"plugins","reviewed");
        WritePlugin(plugin,id,"reviewed",package.Instructions);
        Task<string> Run(params string[] args) => Invoke(binary,temp.Path,args,token);
        string cache;
        if (id == "gemini")
        {
            File.WriteAllText(Path.Combine(plugin,"gemini-extension.json"),"""{"name":"reviewed","version":"1.0.0"}""");
            await Run("extensions","install",plugin,"--consent");
            cache = Path.Combine(temp.Path,".gemini","extensions");
        }
        else
        {
            var codex = id == "codex";
            var dir = Directory.CreateDirectory(Path.Combine(market,codex?".agents/plugins":".claude-plugin"));
            File.WriteAllText(Path.Combine(dir.FullName,"marketplace.json"),codex
                ? """{"name":"xenoboard","interface":{"displayName":"XenoBoard"},"plugins":[{"name":"reviewed","source":{"source":"local","path":"./plugins/reviewed"},"policy":{"installation":"AVAILABLE","authentication":"ON_INSTALL"},"category":"Productivity"}]}"""
                : """{"name":"xenoboard","owner":{"name":"XenoBoard"},"plugins":[{"name":"reviewed","source":"./plugins/reviewed"}]}""");
            if (codex)
            {
                await Run("plugin","marketplace","add",market,"--json");
                await Run("plugin","add","reviewed@xenoboard","--json");
            }
            else
            {
                await Run("plugin","marketplace","add",market);
                await Run("plugin","install","reviewed@xenoboard","--scope","user");
            }
            cache = Path.Combine(temp.Path,codex?".codex":".claude","plugins","cache");
        }
        // Store the validated installed payload in SQLite, never enable a user-wide plugin.
        if (Directory.Exists(cache))
            foreach (var file in Directory.EnumerateFiles(cache,"SKILL.md",SearchOption.AllDirectories))
            {
                var document = File.ReadAllText(file);
                if (document == package.Instructions) return package with { Instructions=document };
            }
        throw new InvalidOperationException("Provider did not return a matching installed skill. Installation cancelled.");
    }
}

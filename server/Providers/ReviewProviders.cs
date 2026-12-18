using System.Diagnostics;
using System.Text.Json;

// No reliable local auth-status command is shared by these runtimes. Never infer login
// from configuration files, CLI installation or the presence of a key.
abstract class ReviewProvider(string id, string name, string docs, string install, string login,
    string? keyName = null) : CliProvider(id, name, docs, install, login,
        ["login", "read", "tools", "streaming", "pause", "cancel", "coordinator"], keyName)
{
    protected override Task<(bool?, bool, string)> Authenticate(string version, string? key, CancellationToken token)
    {
        var ready = OperatingSystem.IsLinux() && File.Exists("/usr/bin/bwrap") &&
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile).StartsWith("/home/", StringComparison.Ordinal);
        return Task.FromResult<(bool?, bool, string)>((null, ready, ready ?
            "Read-only preview. Authentication unverified until execution. Use native sign-in or a supported key."
            : "Requires Linux bubblewrap and a home directory under /home."));
    }
    protected abstract List<string> Arguments(string rules);
    protected abstract CliStream Stream();
    public override async Task<string> Execute(ProviderSession session, Action<Process?> attach,
        Action<ProviderProgress> publish, CancellationToken token)
    {
        var (agent, run, _, plan) = session;
        if (run.Writable && plan == null) return "Read-only provider.";
        var rules = Directory.CreateTempSubdirectory("xeno-review-");
        try
        {
            var args = Arguments(rules.FullName);
            foreach (var plugin in session.PluginDirectories)
            {
                var name = Path.GetFileName(plugin);
                Directory.Move(plugin,Path.Combine(rules.FullName,name));
                args.AddRange(["--plugin-dir","/tmp/rules/"+name]);
            }
            if (run.Model.Length > 0) args.AddRange(["--model", run.Model]);
            var input = plan?.Request(run.Prompt) ??
                $"You are {agent.Name}, {agent.Role}.\n{agent.Instructions}\nInspect files in /tmp/project read-only.\nTask:\n{run.Prompt}";
            return await RunCli(session, args, input, attach, publish, Stream(), token, rules.FullName);
        }
        finally { rules.Delete(true); }
    }
}

sealed class GeminiProvider() : ReviewProvider("gemini", "Gemini CLI",
    "https://geminicli.com/docs/get-started/authentication/",
    "npm install -g @google/gemini-cli", "gemini", "GEMINI_API_KEY")
{
    protected override ProviderModel[] Models => [new("auto", []), new("pro", []), new("flash", []), new("flash-lite", [])];
    protected override CliStream Stream() => new GeminiStream();
    protected override List<string> Arguments(string rules)
    {
        // Plan mode alone may switch to automatic execution in headless mode.
        File.WriteAllText(Path.Combine(rules, "review.toml"), """
            [[rule]]
            toolName = "*"
            decision = "deny"
            priority = 900

            [[rule]]
            toolName = ["read_file","list_directory","glob","grep_search"]
            decision = "allow"
            priority = 950
            """);
        return ["--output-format","stream-json","--admin-policy","/tmp/rules/review.toml",
            "--include-directories","/tmp/project","--allowed-mcp-server-names","xeno-no-mcp",
            "--prompt","Answer the supplied task using only the permitted file tools."];
    }

    sealed class GeminiStream : CliStream
    {
        public override bool Update(JsonElement root)
        {
            switch (Text(root, "type"))
            {
                case "message" when Text(root, "role") == "assistant":
                    Append(Text(root, "content") ?? "");
                    break;
                case "tool_use": Event("tool",Text(root,"tool_name") ?? "Tool","Requested"); Log(Text(root, "tool_name") ?? "Tool"); break;
                case "tool_result": Event("result","Tool",Text(root,"status") ?? "Completed"); Log(Text(root, "status") ?? "Tool completed"); break;
                case "error" when Text(root, "severity") != "warning": Failure(root); break;
                case "result":
                    if (Text(root, "status") != "success") Failure(root);
                    var stats = Field(root, "stats");
                    InputTokens = Count(stats, "input_tokens");
                    Cached = Count(stats, "cached");
                    OutputTokens = Count(stats, "output_tokens");
                    break;
                default: return false;
            }
            return true;
        }
    }
}

sealed class CopilotProvider() : ReviewProvider("copilot", "GitHub Copilot CLI",
    "https://docs.github.com/en/copilot/reference/copilot-cli-reference/cli-programmatic-reference",
    "npm install -g @github/copilot", "copilot login", "COPILOT_GITHUB_TOKEN")
{
    protected override List<string> Arguments(string rules) =>
        ["--no-auto-update","--output-format","json","--no-ask-user","--no-custom-instructions",
         "--disable-builtin-mcps","--disable-mcp-server","computer-use","--add-dir","/tmp/project",
         "--available-tools","view,grep,glob","--allow-tool","read","--deny-tool","shell,write"];
    protected override CliStream Stream() => new CopilotStream();
    sealed class CopilotStream : CliStream
    {
        public override bool Update(JsonElement root)
        {
            var data = Field(root, "data");
            switch (Text(root, "type"))
            {
                case "assistant.message" when Text(data, "content") is string text:
                    Append((Output.Length > 0 ? "\n\n" : "") + text);
                    break;
                case "tool.execution_start": Event("tool",Text(data,"toolName") ?? "Tool","Requested"); Log(Text(data, "toolName") ?? "Tool"); break;
                case "tool.execution_complete": Event("result","Tool","Finished"); Log("Tool finished"); break;
                case "session.error": Failure(root); break;
                case "result":
                    if (Field(root, "isError").ValueKind == JsonValueKind.True) Failure(root);
                    else if (Output.Length == 0 && Text(root, "result") is string result) Append(result);
                    break;
                default: return false;
            }
            return true;
        }
    }
}

sealed class KimiProvider() : ReviewProvider("kimi", "Kimi Code CLI",
    "https://moonshotai.github.io/kimi-cli/en/reference/kimi-command.html",
    "uv tool install kimi-cli", "kimi login")
{
    protected override List<string> Arguments(string rules)
    {
        // Print mode auto-approves tools. Define an explicit agent without Shell or edits.
        File.WriteAllText(Path.Combine(rules, "review.yaml"), """
            version: 1
            agent:
              name: xeno-review
              system_prompt_path: ./system.md
              tools:
                - "kimi_cli.tools.file:ReadFile"
                - "kimi_cli.tools.file:Glob"
                - "kimi_cli.tools.file:Grep"
            """);
        File.WriteAllText(Path.Combine(rules, "system.md"), "Review files in /tmp/project. Never request credentials.");
        return ["--print","--output-format","stream-json","--add-dir","/tmp/project",
            "--agent-file","/tmp/rules/review.yaml","--mcp-config","{\"mcpServers\":{}}"];
    }
    protected override CliStream Stream() => new KimiStream();
    sealed class KimiStream : CliStream
    {
        public override bool Update(JsonElement root)
        {
            if (Text(root, "role") == "tool") { Event("result","Tool","Finished"); Log("Tool finished"); return true; }
            if (Text(root, "role") != "assistant") return false;
            if (Field(root, "tool_calls") is { ValueKind: JsonValueKind.Array } calls)
                foreach (var call in calls.EnumerateArray())
                {
                    var name = Text(Field(call,"function"),"name") ?? "Tool";
                    Event("tool", name, "Requested");
                    Log(name);
                }
            if (Text(root, "content") is string text) Append((Output.Length == 0 ? "" : "\n\n") + text);
            else if (Field(root, "content") is { ValueKind: JsonValueKind.Array } blocks)
                foreach (var part in blocks.EnumerateArray())
                    if (Text(part, "type") == "text" && Text(part, "text") is string content) Append(content);
            return true;
        }
    }
}

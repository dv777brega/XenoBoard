using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

sealed class ClaudeProvider() : CliProvider("claude", "Claude Code",
    "https://code.claude.com/docs/en/cli-reference",
    "Install Claude Code 2.1.248+ from https://code.claude.com/docs/en/setup",
    "claude auth login", ["read", "write", "files", "tools", "streaming", "resume", "usage", "coordinator", "pause", "cancel", "budget", "login"],
    "ANTHROPIC_API_KEY")
{
    // Stable model aliases resolved by the official binary. Account entitlements vary.
    protected override ProviderModel[] Models => [new("sonnet",["low","medium","high"]),
        new("opus",["low","medium","high","xhigh","max"]),new("haiku",[])];

    protected override async Task<(bool?, bool, string)> Authenticate(string version, string? key, CancellationToken token)
    {
        if (Version.Parse(version) < new Version(2, 1, 248))
            return (null, false, "Update to Claude Code 2.1.248+ for restricted workspace tools.");
        var (exit, json) = await Probe(["auth", "status"], key, token);
        if (exit != 0) return (false, false, "Sign in with claude auth login or supply your Anthropic API key.");
        using var doc = JsonDocument.Parse(json);
        var ok = doc.RootElement.TryGetProperty("loggedIn", out var loggedIn) && loggedIn.ValueKind == JsonValueKind.True;
        return (ok, ok, ok ? "CLI reports signed in. Model aliases depend on your account. File tools only."
            : "Claude Code could not confirm sign-in.");
    }

    public override Task<string> Execute(ProviderSession session, Action<Process?> attach,
        Action<ProviderProgress> publish, CancellationToken token)
    {
        var (agent, run, _, plan) = session;
        var tools = plan != null ? "" : run.Writable ? "Read,Glob,Grep,Write,Edit" : "Read,Glob,Grep";
        // Restricted mode confines built-in file tools. Never opt shell tools back in.
        var args = new List<string> { "-p", "--restricted", "--output-format","stream-json", "--verbose",
            "--include-partial-messages", "--permission-mode","dontAsk", "--strict-mcp-config",
            "--disallowedTools","mcp__*", "--disable-slash-commands", "--tools",tools };
        if (tools.Length != 0) args.AddRange(["--allowedTools", tools]);
        if (run.Model.Length > 0) args.AddRange(["--model", run.Model]);
        if (run.Effort.Length > 0) args.AddRange(["--effort", run.Effort]);
        if (agent.Budget is decimal budget) args.AddRange(["--max-budget-usd", budget.ToString(CultureInfo.InvariantCulture)]);
        if (run.SessionId is { Length: > 0 } sessionId)
        {
            if (!Guid.TryParseExact(sessionId, "D", out _)) return Task.FromResult("Invalid Claude session ID.");
            args.AddRange(["--resume", sessionId]);
        }
        if (plan != null) args.AddRange(["--json-schema", plan.Schema]);
        else args.AddRange(["--append-system-prompt", $"You are {agent.Name}, {agent.Role}.\n{agent.Instructions}"]);
        return RunCli(session, args, plan?.Request(run.Prompt) ?? run.Prompt, attach, publish, new ClaudeStream(), token);
    }
}

sealed class ClaudeStream : CliStream
{
    int? partialStart;
    public override bool Update(JsonElement root)
    {
        if (Text(root, "session_id") is string id && Guid.TryParseExact(id, "D", out _)) SessionId = id;
        var message = Field(root, "message");
        switch (Text(root, "type"))
        {
            case "system": return SessionId != null;
            case "stream_event":
                var delta = Field(Field(root, "event"), "delta");
                if (Text(delta, "type") != "text_delta" || Text(delta, "text") is not string chunk) return false;
                partialStart ??= Output.Length;
                Append(chunk);
                return true;
            case "assistant":
            case "user":
                if (Field(message, "content") is not { ValueKind: JsonValueKind.Array } content) return false;
                foreach (var block in content.EnumerateArray())
                {
                    switch (Text(block, "type"))
                    {
                        case "text" when Text(root, "type") == "assistant" && Text(block, "text") is string text:
                            if (partialStart is int offset) Output = Output[..offset];
                            partialStart = null;
                            Append((Output.Length == 0 ? "" : "\n\n") + text);
                            break;
                        case "tool_use":
                            Log($"{Text(block, "name")} {Text(Field(block, "input"), "file_path")}".TrimEnd());
                            break;
                        case "tool_result":
                            if (Text(block, "content") is string detail) Log(detail);
                            else if (Field(block, "content") is { ValueKind: JsonValueKind.Array } parts)
                                foreach (var part in parts.EnumerateArray())
                                    if (Text(part, "text") is string result) Log(result);
                            break;
                    }
                }
                return true;
            case "rate_limit_event":
                Limited = Text(Field(root, "rate_limit_info"), "status") == "rejected";
                return false;
            case "result":
                if (Field(root, "is_error").ValueKind == JsonValueKind.True || Text(root, "subtype") != "success")
                    Failure(root);
                else if (Field(root, "structured_output") is { ValueKind: JsonValueKind.Object } plan)
                    Append(plan.GetRawText(), true);
                else if (Output.Length == 0 && Text(root, "result") is string final) Append(final);
                if (Field(root, "permission_denials") is { ValueKind: JsonValueKind.Array } denied)
                    foreach (var request in denied.EnumerateArray()) Log($"Permission denied: {Text(request, "tool_name")}");
                var usage = Field(root, "usage");
                Cached = Count(usage, "cache_read_input_tokens");
                InputTokens = Count(usage, "input_tokens") + (Cached ?? 0) + (Count(usage, "cache_creation_input_tokens") ?? 0);
                OutputTokens = Count(usage, "output_tokens");
                return true;
            default: return false;
        }
    }
}

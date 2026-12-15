using System.Text.Json;

// Only publish intended user-facing items. Keep reasoning and raw diagnostics out of history.
sealed class CodexProgress(bool planning) : CliStream
{
    string? commandId;
    public override bool Update(JsonElement root)
    {
        var type = Text(root, "type");
        if (type == "turn.failed") { Failure(root); return true; }
        if (type == "turn.completed" && root.TryGetProperty("usage", out var usage)
            && usage.ValueKind == JsonValueKind.Object)
        {
            InputTokens = Count(usage, "input_tokens");
            Cached = Count(usage, "cached_input_tokens");
            OutputTokens = Count(usage, "output_tokens");
            return true;
        }
        if (type is not ("item.completed" or "item.started") || !root.TryGetProperty("item", out var item))
            return false;
        var kind = Text(item, "type");
        if (kind == "agent_message" && type == "item.completed" && Text(item, "text") is { Length: > 0 } text)
        {
            Append((planning || Output.Length == 0 ? "" : "\n\n") + text, planning);
            return true;
        }
        var state = Text(item,"status") ?? (type == "item.started" ? "started" : "completed");
        if (kind == "file_change" && Field(item,"changes") is {ValueKind:JsonValueKind.Array} files)
        {
            foreach (var change in files.EnumerateArray())
                Event("file", Text(change,"kind") ?? "File change", state, Text(change,"path"));
            return true;
        }
        if (kind == "mcp_tool_call")
        {
            Event("tool",Text(item,"tool") ?? "MCP",state);
            return true;
        }
        if (kind != "command_execution") return false;
        var id = Text(item, "id");
        var entry = commandId == null || commandId != id ? $"$ {Text(item, "command")}\n" : "";
        commandId = id;
        if (type == "item.completed")
        {
            entry += Text(item, "aggregated_output")?.TrimEnd() + "\n";
            if (item.TryGetProperty("exit_code", out var exit) && exit.ValueKind == JsonValueKind.Number)
                entry += $"[exit {exit}]\n";
        }
        var exitCode = Field(item,"exit_code");
        var outcome = exitCode.ValueKind == JsonValueKind.Number ? $"Exit {exitCode}" : state;
        Event("command",outcome, Text(item,"command") ?? "");
        Log(entry.TrimEnd());
        return true;
    }
}

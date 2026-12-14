using System.Text.Json;
using System.Text.RegularExpressions;

// Only publish intended user-facing items. Keep reasoning and raw diagnostics out of history.
sealed class CodexProgress(bool planning)
{
    public string Output { get; private set; } = "";
    public string Terminal { get; private set; } = "";
    public long? InputTokens { get; private set; }
    public long? CachedInputTokens { get; private set; }
    public long? OutputTokens { get; private set; }
    public bool Failed { get; private set; }
    string? commandId;
    const int limit = 64000;

    static string? Text(JsonElement element, string key) =>
        element.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    static long? Count(JsonElement usage, string key) =>
        usage.TryGetProperty(key, out var count) && count.ValueKind == JsonValueKind.Number
        && count.TryGetInt64(out var number) && number >= 0 ? number : null;

    static readonly Regex secrets = new(
        @"(?i)(?:sk-[a-z0-9_-]{16,}|gh[pousr]_[a-z0-9_]{16,}|Bearer\s+\S+|\b[\w-]*(?:token|api_key|password|secret)\s*=\s*\S+)",
        RegexOptions.NonBacktracking);

    public bool Update(JsonElement root)
    {
        var type = Text(root, "type");
        if (type == "turn.failed") Failed = true;
        if (type == "turn.completed" && root.TryGetProperty("usage", out var usage)
            && usage.ValueKind == JsonValueKind.Object)
        {
            InputTokens = Count(usage, "input_tokens");
            CachedInputTokens = Count(usage, "cached_input_tokens");
            OutputTokens = Count(usage, "output_tokens");
            return true;
        }
        if (type is not ("item.completed" or "item.started") || !root.TryGetProperty("item", out var item))
            return false;
        var kind = Text(item, "type");
        if (kind == "agent_message" && type == "item.completed" && Text(item, "text") is { Length: > 0 } text)
        {
            if (planning || Output.Length == 0) Output = text;
            else if (Output.Length < limit) Output += "\n\n" + text;
            if (Output.Length > limit) Output = Output[..(limit - 19)] + "\n[output truncated]";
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
        Terminal += secrets.Replace(entry, "[redacted]");
        if (Terminal.Length > limit) Terminal = "[earlier output omitted]\n" + Terminal[^(limit - 26)..];
        return true;
    }
}

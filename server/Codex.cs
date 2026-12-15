using System.Diagnostics;
using System.Text.Json;

sealed class Codex() : CliProvider("codex", "Codex", "https://developers.openai.com/codex/cli/",
    "npm install -g @openai/codex", "codex login",
    ["read", "write", "tools", "usage", "streaming", "pause", "coordinator", "cancel", "login"])
{
    protected override ProviderModel[] Models => Platform.CodexModels();

    protected override async Task<(bool?, bool, string)> Authenticate(string version, string? key, CancellationToken token)
    {
        var (exit, _) = await Probe(["login", "status"], null, token);
        return exit == 0 ? (true, true, "Codex CLI ready") : (false, false, "Run codex login in a terminal to connect.");
    }

    public override async Task<string> Execute(ProviderSession session, Action<Process?> attach,
        Action<ProviderProgress> publish, CancellationToken token)
    {
        var (agent, run, directory, plan) = session;
        var writable = run.Writable && plan == null;
        var args = new List<string> { "exec", "--json", "--ephemeral", "--ignore-user-config",
            "--sandbox", writable ? "workspace-write" : "read-only", "--skip-git-repo-check",
            "--cd", directory };
        if (writable) args.AddRange(["-c", "sandbox_workspace_write.exclude_slash_tmp=true",
            "-c", "sandbox_workspace_write.exclude_tmpdir_env_var=true"]);
        if (run.Model.Length > 0) args.AddRange(["--model", run.Model]);
        if (run.Effort.Length > 0) args.AddRange(["-c", $"model_reasoning_effort={JsonSerializer.Serialize(run.Effort)}"]);
        string? schema = null;
        try
        {
            if (plan != null)
            {
                schema = Path.GetTempFileName();
                await File.WriteAllTextAsync(schema, plan.Schema, token);
                args.AddRange(["--output-schema", schema]);
            }
            args.Add("-");
            var mode = writable
                ? "Edit and test only this project. If tests need temporary files, use a temporary directory under the project for TMPDIR and clean it up."
                : "Work read-only.";
            var request = plan?.Request(run.Prompt) ?? $"""
                You are {agent.Name}, {agent.Role}. {mode} Do not delegate to other agents.
                {agent.Instructions}
                Task:
                {run.Prompt}
                """;
            return await RunCli(session, args, request, attach, publish, new CodexProgress(plan != null), token);
        }
        finally
        {
            if (schema != null) File.Delete(schema);
        }
    }
}

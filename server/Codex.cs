using System.Diagnostics;
using System.Text.Json;
using XenoBoard.Data;

record CodexStatus(bool Available, string Version, string Message);

sealed class Codex(IHostEnvironment environment)
{
    readonly string binary = Environment.GetEnvironmentVariable("XENO_CODEX") ?? "codex";
    readonly string workspace = Path.GetFullPath(Environment.GetEnvironmentVariable("XENO_WORKSPACE")
        ?? environment.ContentRootPath);
    readonly Lock probeLock = new();
    Task<CodexStatus>? probe;
    DateTime refresh;

    public Task<CodexStatus> Status()
    {
        lock (probeLock)
        {
            if (probe == null || (probe.IsCompleted && refresh <= DateTime.UtcNow))
            {
                refresh = DateTime.UtcNow.AddSeconds(30);
                probe = Probe();
            }
            return probe;
        }
    }

    Process Start(string directory, params string[] args)
    {
        var group = args[0] == "exec" && OperatingSystem.IsLinux() && File.Exists("/usr/bin/setsid");
        var info = new ProcessStartInfo(group ? "/usr/bin/setsid" : binary)
        {
            WorkingDirectory = directory,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        if (group) info.ArgumentList.Add(binary);
        foreach (var arg in args) info.ArgumentList.Add(arg);
        return Process.Start(info) ?? throw new InvalidOperationException("Could not launch Codex.");
    }

    static void Terminate(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { } // Process exited during cancellation.
    }

    async Task<CodexStatus> Probe()
    {
        if (!Directory.Exists(workspace)) return new(false, "", "XENO_WORKSPACE directory is missing.");
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            using var check = Start(workspace, "--version");
            using var stopCheck = timeout.Token.Register(() => Terminate(check));
            check.StandardInput.Close();
            var stdout = check.StandardOutput.ReadToEndAsync();
            var stderr = check.StandardError.ReadToEndAsync();
            await Task.WhenAll(stdout, stderr, check.WaitForExitAsync(timeout.Token));
            if (check.ExitCode != 0) return new(false, "", "Could not check Codex version.");
            var version = (await stdout).Trim();

            using var login = Start(workspace, "login", "status");
            using var stopLogin = timeout.Token.Register(() => Terminate(login));
            login.StandardInput.Close();
            await Task.WhenAll(login.StandardOutput.BaseStream.CopyToAsync(Stream.Null),
                login.StandardError.BaseStream.CopyToAsync(Stream.Null), login.WaitForExitAsync(timeout.Token));
            return login.ExitCode == 0
                ? new(true, version, "Codex CLI ready")
                : new(false, version, "Run codex login in a terminal to connect.");
        }
        catch (OperationCanceledException) { return new(false, "", "Codex status check timed out."); }
        catch (System.ComponentModel.Win32Exception) { return new(false, "", "Install Codex CLI or set XENO_CODEX."); }
    }

    public async Task<string> Execute(Agent agent, Run run, string directory, Coordinator? plan,
        Action<Process?> attach, Action<CodexProgress> publish, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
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
            using var process = Start(directory, args.ToArray());
            using var registration = token.Register(() => Terminate(process));
            attach(process);
            var diagnostics = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
            try
            {
                var mode = writable
                    ? "Edit and test only this project. If tests need temporary files, use a temporary directory under the project for TMPDIR and clean it up."
                    : "Work read-only.";
                var request = plan?.Request(run.Prompt) ?? $"""
                    You are {agent.Name}, {agent.Role}. {mode} Do not delegate to other agents.
                    {agent.Instructions}

                    Task:
                    {run.Prompt}
                    """;
                await process.StandardInput.WriteAsync(request.AsMemory(), token);
                process.StandardInput.Close();
                var progress = new CodexProgress(plan != null);
                while (await process.StandardOutput.ReadLineAsync(token) is { } line)
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    using var doc = JsonDocument.Parse(line);
                    if (progress.Update(doc.RootElement)) publish(progress);
                }
                await Task.WhenAll(diagnostics, process.WaitForExitAsync(token));
                token.ThrowIfCancellationRequested();
                if (progress.Failed || process.ExitCode != 0)
                    return $"Codex failed (exit {process.ExitCode}). Check CLI authentication, connectivity and usage limits.";
                return progress.Output.Length > 0 ? "" : "Codex returned no message.";
            }
            finally
            {
                attach(null);
                Terminate(process);
            }
        }
        finally
        {
            if (schema != null) File.Delete(schema);
        }
    }
}

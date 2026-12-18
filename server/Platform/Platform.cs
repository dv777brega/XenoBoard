using XenoBoard.Data;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Runtime.InteropServices;

static class Platform
{
    static readonly string Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    static readonly string Workspace = Path.GetFullPath(Environment.GetEnvironmentVariable("XENO_WORKSPACE") ?? Directory.GetCurrentDirectory());
    internal static string DefaultProject => Workspace;
    static readonly Dictionary<string, (NewRun Request, DateTime Expiration, string Profiles, string[] WriteScope)> Approvals = new();
    static readonly Lock SampleLock = new();
    static (long Total, long Idle) previous;
    static double? lastCpu;
    static long sampled;


    public static void Map(WebApplication app)
    {
        app.MapGet("/api/system", () =>
        {
            var (cpuPercent, ramUsedBytes, ramTotalBytes) = Resources();
            return Results.Ok(new { cpuPercent, ramUsedBytes, ramTotalBytes, workspace = Workspace,
                desktop=Desktop.Enabled, windows=OperatingSystem.IsWindows(), models = CodexModels(), canPause = Tools.Setsid!=null });
        });
        app.MapGet("/api/projects", async (string? path, CancellationToken token) =>
        {
            path = Canonical(string.IsNullOrEmpty(path) ? Workspace : path);
            if (path == null) return Invalid("Choose an existing absolute directory.");
            try
            {
                var directories = Directory.EnumerateDirectories(path)
                    .Where(p => !Path.GetFileName(p).StartsWith('.'))
                    .Order(StringComparer.OrdinalIgnoreCase).ToArray();
                var git = await GitRoot(path, token);
                return Results.Ok(new { path, parent = Directory.GetParent(path)?.FullName, directories, git });
            }
            catch (Exception e) when (e is UnauthorizedAccessException or IOException)
            {
                return Invalid("Cannot read this directory.");
            }
        });
        app.MapPost("/api/approval", async (NewRun input, BoardStore db, ProviderRegistry providers,
            Dispatcher dispatcher, CancellationToken token) =>
        {
            if (!input.Writable || string.IsNullOrWhiteSpace(input.Prompt) || input.Prompt.Length > 8000
                || string.IsNullOrWhiteSpace(input.AgentId) || input.Provider == null)
                return Invalid("Specify a writable task and agent.");
            var (request, error) = Normalize(input);
            if (error != null) return Invalid(error);
            if (db.GetAgent(input.AgentId) is not Agent agent) return Invalid("Choose an existing agent.");
            var provider = input.Provider.Length == 0 ? agent.Provider : input.Provider;
            if (!providers.Has(provider) || agent.Id != "xeno" && agent.Provider != provider)
                return Invalid("Use the profile's configured provider.");
            var roster = agent.Id == "xeno" ? db.Agents() : [];
            var rosterCheck = providers.InspectRoster(roster, token);
            var info = await providers.Info(provider, token);
            var runtimes = await rosterCheck;
            var writeScope = roster.Where(a => ProviderRegistry.WriteIssue(runtimes[a.Provider], a) == null).Select(a => a.Id).ToArray();
            if (agent.Id == "xeno")
            {
                if (!info.Available || !info.Capabilities.Contains("coordinator"))
                    return Invalid($"Workspace-write delegation is unavailable through {info.Name}. {info.Message}");
                if (writeScope.Length == 0)
                    return Invalid("Workspace-write is unavailable because no available delegated profile can write to the workspace.");
                if (input.WriteAgentIds is string[] selected)
                {
                    if (selected.Length == 0 || selected.Distinct().Count() != selected.Length || selected.Any(id => !writeScope.Contains(id)))
                        return Invalid("Workspace-write is unavailable for one or more selected delegates. Review the roster and confirm again.");
                    writeScope = selected;
                }
            }
            else if (ProviderRegistry.WriteIssue(info, agent) is string issue) return Invalid(issue);

            var approval = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            lock (dispatcher.Gate)
            {
                if (db.GetAgent(input.AgentId) != agent || agent.Id == "xeno" && !roster.SequenceEqual(db.Agents()))
                    return Invalid("The profile or delegation roster changed. Review permissions and retry.");
                lock (Approvals)
                {
                    foreach (var key in Approvals.Where(kv => kv.Value.Expiration <= DateTime.UtcNow).Select(kv => kv.Key).ToArray())
                        Approvals.Remove(key);
                    if (Approvals.Count >= 128) return Invalid("Too many pending approvals. Wait two minutes.");
                    Approvals.Add(approval, (request, DateTime.UtcNow.AddMinutes(2), Snapshot(request, db), writeScope));
                }
            }
            return Results.Ok(new { approval, writeScope });
        });
    }

    static string Snapshot(NewRun request, BoardStore db) => Convert.ToHexString(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(new {
            agents = db.Agents().Where(a => request.AgentId == "xeno" || a.Id == request.AgentId),
            extensions = db.ExtensionState(request.Project, request.AgentId)
        })));

    static IResult Invalid(string error) => Results.BadRequest(new { error });

    public static (string[] WriteScope, string? Error) CheckApproval(NewRun input, BoardStore db)
    {
        if (!input.Writable) return ([], null);
        var (request, error) = Normalize(input);
        if (error != null) return ([], error);
        lock (Approvals)
        {
            if (!Approvals.Remove(input.Approval ?? "", out var grant) || grant.Expiration <= DateTime.UtcNow
                || grant.Request != request || grant.Profiles != Snapshot(request, db))
                return ([], "Confirm workspace write access for this specific run.");
            return (grant.WriteScope, null);
        }
    }

    public static (NewRun, string?) Normalize(NewRun input)
    {
        var path = Canonical(string.IsNullOrEmpty(input.Project) ? Workspace : input.Project);
        if (path == null) return (input, "Choose an existing absolute project directory.");
        if (input.Writable && (Path.GetPathRoot(path)==path || path==Canonical(Home)))
            return (input, "Select a specific project directory for write access.");
        if (input.Isolate && !Directory.Exists(Path.Combine(path, ".git")) && !File.Exists(Path.Combine(path, ".git")))
            return (input, "Isolation requires a Git project root with a commit.");
        var model = input.Model ?? "";
        var effort = input.Effort ?? "";
        return (input with { Project = path, Approval = "", Model = model, Effort = effort, WriteAgentIds = null }, null);
    }

    [DllImport("libc", SetLastError = true)]
    static extern IntPtr realpath(string path, IntPtr buffer);

    internal static string? Canonical(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.Any(char.IsControl) ||
            (OperatingSystem.IsWindows() && (path.Length<3 || path[1]!=':' || path.AsSpan(2).Contains(':'))) ||
            !Directory.Exists(path)) return null;
        if (OperatingSystem.IsWindows()) return WinNative.DirectoryPath(path);
        var value = realpath(path, IntPtr.Zero);
        try { return Marshal.PtrToStringUTF8(value); }
        finally { Marshal.FreeHGlobal(value); }
    }

    internal static ProviderModel[] CodexModels()
    {
        var dir = Environment.GetEnvironmentVariable("CODEX_HOME") ?? Path.Combine(Home, ".codex");
        try
        {
            using var data = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(dir, "models_cache.json")));
            return data.RootElement.GetProperty("models").EnumerateArray()
                .Where(m => !m.TryGetProperty("visibility", out var visibility) || visibility.GetString() == "list")
                .Select(m => new ProviderModel(m.GetProperty("slug").GetString()!,
                    m.GetProperty("supported_reasoning_levels").EnumerateArray()
                    .Select(e => e.GetProperty("effort").GetString()!).ToArray())).ToArray();
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException or InvalidOperationException or KeyNotFoundException)
        {
            return [];
        }
    }

    static (double?, long?, long?) Resources()
    {
        if (!OperatingSystem.IsLinux()) return (null, null, null);
        lock (SampleLock)
        {
            try
            {
                if (previous.Total == 0 || Environment.TickCount64 - sampled >= 500)
                {
                    var stats = File.ReadLines("/proc/stat").First().Split(' ', StringSplitOptions.RemoveEmptyEntries)
                        .Skip(1).Take(8).Select(long.Parse).ToArray();
                    var total = stats.Sum();
                    var idle = stats[3] + stats[4];
                    if (previous.Total > 0 && total > previous.Total)
                        lastCpu = Math.Round(Math.Clamp(100d * (1 - (double)(idle - previous.Idle) / (total - previous.Total)), 0, 100), 1);
                    previous = (total, idle);
                    sampled = Environment.TickCount64;
                }
                var mem = File.ReadLines("/proc/meminfo").Take(3)
                    .Select(line => long.Parse(line.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1]) * 1024).ToArray();
                return (lastCpu, mem[0] - mem[2], mem[0]);
            }
            catch (IOException) { return (null, null, null); }
        }
    }

    internal static async Task<bool> GitRoot(string project, CancellationToken token)
    {
        if (!Directory.Exists(Path.Combine(project, ".git")) && !File.Exists(Path.Combine(project, ".git"))) return false;
        try { return await Git(project, token, "rev-parse", "--verify", "HEAD^{commit}"); }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException) { return false; }
    }

    public static async Task<string> Worktree(string project, string id, CancellationToken token)
    {
        if (!await GitRoot(project, token)) throw new InvalidOperationException("Git isolation requires a committed HEAD.");
        var root = Tools.Data;
        var path = Path.GetFullPath(Path.Combine(root, "worktrees", id));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (!await Git(project, token, "worktree", "add", "--detach", path, "HEAD"))
            throw new InvalidOperationException("Could not create Git worktree.");
        return path;
    }

    static async Task<bool> Git(string project, CancellationToken token, params string[] args)
    {
        var start = new ProcessStartInfo(Tools.Git)
        {
            WorkingDirectory = project, UseShellExecute = false, RedirectStandardOutput = true,
            RedirectStandardError = true, RedirectStandardInput = true
        };
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        foreach (var arg in new[] { "-c", Tools.DisableGitHooks }.Concat(args)) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        process.StandardInput.Close();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(60));
        using var stop = limit.Token.Register(() =>
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
        });
        await Task.WhenAll(process.StandardOutput.BaseStream.CopyToAsync(Stream.Null),
            process.StandardError.BaseStream.CopyToAsync(Stream.Null), process.WaitForExitAsync());
        token.ThrowIfCancellationRequested();
        return process.ExitCode == 0;
    }
}

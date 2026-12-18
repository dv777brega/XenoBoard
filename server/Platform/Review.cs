using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using XenoBoard.Data;

// Build a patch from the isolated checkout without changing its index or the user's staging area.
static class Review
{
    record Approval(string Digest, bool Confirm);
    record Preview(string Diff, string Digest, bool Conflict, string Reason);
    static readonly SemaphoreSlim Gate = new(1);
    public static void Map(WebApplication app)
    {
        app.MapGet("/api/project-review", async (string project, CancellationToken token) =>
        {
            if (Platform.Canonical(project) != project || !await Platform.GitRoot(project,token))
                return Results.BadRequest(new {error = "Select a Git repository with a committed HEAD."});
            var log = await Git(project,null,null,token,"log","-30","--format=%h%x09%cs%x09%s","HEAD");
            var diff = await Git(project,null,null,token,"diff","--no-ext-diff","--no-textconv","--no-renames","HEAD","--");
            var status = await Git(project,null,null,token,"status","--porcelain","--untracked-files=normal");
            return Results.Ok(new {
                checkpoints = Secrets.Redact(log ?? "").Split('\n',StringSplitOptions.RemoveEmptyEntries),
                files = Secrets.Redact(status ?? "").Split('\n',StringSplitOptions.RemoveEmptyEntries),
                diff = Secrets.Redact(diff ?? ""), truncated = diff == null || status == null
            });
        });
        app.MapGet("/api/runs/{id}/review", async (string id, BoardStore db, CancellationToken token) =>
            db.GetRun(id) is Run run ? Results.Ok(await Inspect(run, token)) : Results.NotFound());
        app.MapPost("/api/runs/{id}/merge", async (string id, Approval input, BoardStore db, CancellationToken token) =>
        {
            if (!input.Confirm || string.IsNullOrEmpty(input.Digest))
                return Results.BadRequest(new { error = "Review and confirm the patch before applying." });
            await Gate.WaitAsync(token);
            try
            {
                if (db.GetRun(id) is not Run run) return Results.NotFound();
                var preview = await Inspect(run, token);
                if (preview.Conflict || preview.Digest != input.Digest)
                    return Results.Conflict(new { error = preview.Conflict ? preview.Reason : "Patch changed. Review it again." });
                if (await Git(run.Project, null, preview.Diff, token, "apply", "--whitespace=nowarn", "-") == null)
                    return Results.Conflict(new { error = "Could not apply this patch cleanly." });
                db.ConfirmDelivery(run.Id);
                db.PostMessage(run.Project,"user",run.AgentId,"review",
                    "Approved and applied worktree patch " + input.Digest[..12] + " to the checkout.",run.Id);
                return Results.Ok(new { applied = true });
            }
            finally { Gate.Release(); }
        });
    }

    public static async Task<string> ArtifactPatch(Run run, CancellationToken token)
    {
        if (run.Worktree == null) return "";
        return (await Inspect(run, token)).Diff;
    }

    static async Task<Preview> Inspect(Run run, CancellationToken token)
    {
        static Preview Blocked(string reason) => new("", "", true, reason);
        if (run.Status != "completed" || run.Worktree is not string path || !run.Writable ||
            Platform.Canonical(path) != path || Platform.Canonical(run.Project) != run.Project)
            return Blocked("Select a completed writable worktree with both directories available.");
        var temp = Directory.CreateTempSubdirectory("xeno-review-");
        var index = Path.Combine(temp.FullName, "index");
        try
        {
            var head = await Git(path, null, null, token, "rev-parse", "HEAD");
            if (head == null || head != await Git(run.Project, null, null, token, "rev-parse", "HEAD"))
                return Blocked("The source and worktree commits differ. Review manually.");
            if (await Git(path, index, null, token, "read-tree", "HEAD") == null ||
                await Git(path, index, null, token, "add", "-A", "--", ".") == null)
                return Blocked("Could not read worktree changes.");
            var patch = await Git(path, index, null, token, "diff", "--cached", "--no-ext-diff",
                "--no-textconv", "--no-renames", "--full-index", "HEAD", "--");
            if (string.IsNullOrEmpty(patch)) return Blocked("No changes or patch exceeds the review limit.");
            if (patch.Contains("Binary files ") || patch.Contains("mode 120000")
                || Secrets.Redact(patch) != patch || patch.Contains('\uFFFD') || patch.Contains("mode 160000"))
                return Blocked("Sensitive, binary or linked files require manual review.");
            var dirty = await Git(run.Project, null, null, token, "status", "--porcelain");
            var conflict = dirty != "" || await Git(run.Project, null, patch, token, "apply", "--check", "-") == null;
            var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(run.Id + head + patch)));
            return new(patch, digest, conflict, conflict ? "Resolve local changes or conflicts before applying." : "");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        { return Blocked("Git review failed. Check both directories."); }
        finally { temp.Delete(true); }
    }

    static async Task<string?> Git(string cwd, string? index, string? input, CancellationToken token, params string[] args)
    {
        var start = new ProcessStartInfo("/usr/bin/git")
        {
            WorkingDirectory = cwd, UseShellExecute = false, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        start.Environment["GIT_OPTIONAL_LOCKS"] = "0";
        if (index != null) start.Environment["GIT_INDEX_FILE"] = index;
        foreach (var arg in new[] { "-c", "core.hooksPath=/dev/null", "-c", "core.fsmonitor=false" }.Concat(args))
            start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        using var stop = limit.Token.Register(() => { try { process.Kill(true); } catch (InvalidOperationException) { } });
        var stderr = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
        if (input != null) await process.StandardInput.WriteAsync(input.AsMemory(), limit.Token);
        process.StandardInput.Close();
        var buffer = new char[256 * 1024];
        var count = await process.StandardOutput.ReadBlockAsync(buffer.AsMemory(), limit.Token);
        if (count == buffer.Length) { process.Kill(true); return null; }
        await Task.WhenAll(stderr, process.WaitForExitAsync(limit.Token));
        return process.ExitCode == 0 ? new string(buffer, 0, count) : null;
    }
}

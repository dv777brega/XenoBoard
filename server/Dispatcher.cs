using System.Diagnostics;
using System.Runtime.InteropServices;
using XenoBoard.Data;

sealed class Dispatcher(BoardStore db, Codex codex, ILogger<Dispatcher> log) : BackgroundService
{
    sealed record Job(Agent Agent, Run Run, Coordinator? Plan)
    {
        public bool Exclusive => Run.Writable && !Run.Isolate && Agent.Id != "xeno";
    }

    sealed class Active(Job job, CancellationTokenSource cancellation)
    {
        public Job Job => job;
        public CancellationTokenSource Cancellation => cancellation;
        public Process? Process { get; set; }
    }

    readonly List<Job> pending = new();
    readonly SemaphoreSlim available = new(0);
    readonly Dictionary<string, Active> running = new();
    public object Gate { get; } = new();
    public bool Full => running.Count + pending.Count >= 32;

    // Callers hold Gate from validation through enqueue.
    public Run Submit(Agent agent, NewRun input, string? parent = null)
    {
        var run = db.CreateRun(agent.Id, input.Prompt.Trim(), input.Project, input.Model,
            input.Effort, input.Writable, input.Isolate, parent);
        pending.Add(new(agent, run, agent.Id == "xeno" ? new Coordinator(db.Agents()) : null));
        available.Release();
        return run;
    }

    public bool Cancel(string id)
    {
        lock (Gate)
        {
            if (!db.CancelRun(id)) return false;
            if (running.TryGetValue(id, out var active)) active.Cancellation.Cancel();
            else if (pending.RemoveAll(job => job.Run.Id == id) > 0) available.Wait(0);
            return true;
        }
    }

    [DllImport("libc", EntryPoint = "kill")]
    static extern int Signal(int pid, int signal);

    public bool ChangePause(string id, bool pause)
    {
        lock (Gate)
        {
            if (!OperatingSystem.IsLinux() || !running.TryGetValue(id, out var active)
                || active.Process is not { HasExited: false } process
                || db.GetRun(id)?.Status != (pause ? "running" : "paused")) return false;
            // setsid gives each CLI a separate process group, including the Node wrapper.
            const int stop = 19, resume = 18;
            if (Signal(-process.Id, pause ? stop : resume) != 0) return false;
            if (pause ? db.PauseRun(id) : db.ResumeRun(id)) return true;
            Signal(-process.Id, pause ? resume : stop);
            return false;
        }
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(Worker(stoppingToken), Worker(stoppingToken));

    bool CanRun(Job job) => !job.Exclusive || !running.Values.Any(other =>
        other.Job.Exclusive && other.Job.Run.Project == job.Run.Project);

    async Task Worker(CancellationToken shutdown)
    {
        while (!shutdown.IsCancellationRequested)
        {
            await available.WaitAsync(shutdown);
            Job job;
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
            lock (Gate)
            {
                var index = pending.FindIndex(CanRun);
                if (index < 0) continue;
                job = pending[index];
                pending.RemoveAt(index);
                if (!db.StartRun(job.Run.Id)) continue;
                running.Add(job.Run.Id, new(job, cancellation));
            }
            var run = job.Run;
            var id = run.Id;
            var output = "";
            try
            {
                cancellation.CancelAfter(TimeSpan.FromMinutes(15));
                var plan = job.Plan;
                var directory = run.Project;
                if (Platform.Canonical(directory) != directory)
                {
                    db.FinishRun(id, "failed", "", "Project path changed or disappeared while queued.");
                    continue;
                }
                if (run.Isolate && plan == null)
                {
                    directory = await Platform.Worktree(run.Project, id, cancellation.Token);
                    if (!db.SetWorktree(id, directory)) continue;
                }
                var error = await codex.Execute(job.Agent, run, directory, plan, process =>
                {
                    lock (Gate) running[id].Process = process;
                }, progress =>
                {
                    output = progress.Output;
                    db.SetProgress(id, output, progress.Terminal, progress.InputTokens,
                        progress.CachedInputTokens, progress.OutputTokens);
                }, cancellation.Token);
                lock (Gate)
                {
                    cancellation.Token.ThrowIfCancellationRequested();
                    if (error.Length == 0 && plan != null)
                        error = Delegate(run, plan, ref output);
                    db.FinishRun(id, error.Length == 0 ? "completed" : "failed", output, error);
                }
            }
            catch (OperationCanceledException)
            {
                if (shutdown.IsCancellationRequested) db.CancelRun(id);
                else db.FinishRun(id, "failed", output, "Codex exceeded the 15 minute limit.");
            }
            catch (Exception ex)
            {
                log.LogError(ex, "Error in run {Id}", id);
                db.FinishRun(id, "failed", output, "Execution failed. Check the project and server log.");
            }
            finally
            {
                lock (Gate)
                {
                    running.Remove(id);
                    // A queued write may have been blocked by another write to the same project.
                    if (pending.Count > available.CurrentCount) available.Release();
                }
            }
        }
    }

    string Delegate(Run parent, Coordinator coordinator, ref string output)
    {
        var jobs = coordinator.Parse(output);
        if (jobs == null) return "XENO returned an invalid delegation plan.";
        if (pending.Count + running.Count - 1 + jobs.Count > 32) return "Not enough queue space for the plan.";
        if (jobs.Any(job => db.GetAgent(job.Agent.Id) != job.Agent))
            return "A selected profile changed during planning. Please restart.";
        foreach (var (agent, prompt) in jobs)
            Submit(agent, new NewRun(agent.Id, prompt, parent.Project, parent.Model,
                parent.Effort, parent.Writable, parent.Isolate), parent.Id);
        output = string.Join("\n\n", jobs.Select(j => $"{j.Agent.Name} · {j.Prompt}"));
        return "";
    }
}

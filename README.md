# XenoBoard

XenoBoard is a single-user development dashboard. The Angular client talks to an ASP.NET Core service on loopback. The service launches authenticated Codex CLI processes and stores profiles, transcripts, execution settings and reported usage in SQLite. A browser tab can close without cancelling work.

## Open the command center

On this KDE installation, launch **XenoBoard** from the desktop or application menu. The launcher starts the user service if needed and opens [Mission control](http://localhost:5180) in the default browser. No terminal is needed for ordinary runs.

1. Select **Project** and browse to a trusted project, or enter an absolute path. Hidden folders can be entered by path.
2. Select a profile in the network or choose **XENO** for automatic delegation. Use **Agents** to create or edit reusable instructions.
3. Choose the CLI default or select a model and effort from the local Codex catalog. Availability and quota are determined by the signed-in account. A missing catalog leaves CLI defaults available.
4. Describe the task. Read-only is the default. Choose workspace-write and review the confirmation to allow editing and running tests. Direct edits change the selected directory. Cancellation does not undo writes.
5. Open a run to view conversation and terminal events, reported token counts, linked jobs, or process controls. The CLI publishes agent messages and command events as they become available. Command output can arrive together at command completion. The terminal is a transcript. **Continue** drafts a fresh run with editable excerpts from the previous prompt and response. It selects the existing worktree when available. It does not restore hidden session state.

**XENO** plans in read-only mode and assigns up to four independent tasks to distinct profiles. Jobs inherit the chosen scope. Approving a writable plan authorizes the delegated jobs. Planner completion means dispatch succeeded. Check the child statuses and results individually. Each child can be cancelled independently.

**Git worktrees** require a Git project root with a commit. Each isolated job starts at committed HEAD, excluding uncommitted and untracked files. Its detached worktree stays on disk under the data directory in `worktrees/<run-id>`. Review changes at the path shown in run details. Changes are never merged automatically. Deleting history leaves worktrees intact. After saving the changes you want, use Git's normal worktree management to remove clean worktrees.

## Operation and limits

- Two jobs can execute concurrently, with room for 32 queued and running jobs combined. Direct writes to the same project path run serially. Avoid overlapping nested directories.
- Pause and resume use Linux process-group signals when setsid is available. Pausing holds a worker and does not pause the 15-minute timeout or guarantee remote inference stops. Cancelling terminates local execution. Restart submits a fresh job with the same options and current profile, with new approval for writes.
- The dashboard shows active jobs plus the 100 most recent finished jobs. Token counts come from CLI events. Cached input is included in input. Missing counts are unknown. Usage is limited to the jobs shown and is not an account bill. CPU and RAM are host-wide Linux counters.
- Restarting the service interrupts unfinished runs. Check for active work first. Removing a profile preserves run history.
- Use a trusted single-user machine. The API checks loopback and browser origin but has no user authentication. Local applications can access the API, including approval requests. Each write grant expires after two minutes, is single-use and is bound to the task, profile, project and execution options. A coordinator grant covers the selected roster.
- Only run trusted projects with trusted profiles. The Codex sandbox controls writes. Read-only does not ensure confidentiality. A model may see workspace content and command output. Prompts, messages and terminal logs can contain sensitive data. SQLite stores them unencrypted. Protect the data directory and stop the service before backing it up.

## Install or rebuild

Use Linux, Node 26 with npm, .NET SDK 10, Git and a signed-in Codex CLI. On a new machine, authenticate the CLI once. The launcher checks PATH plus `~/.dotnet` and `~/.local/bin`.

```sh
./xenoboard build
./desktop/install
```

The KDE installer uses xdg-user-dir, desktop-file-validate and kbuildsycoca6. The launcher uses systemd user services, curl, xdg-open and kdialog. Reinstall shortcuts if you move the project. Use `./xenoboard serve` to run a built copy in the foreground or `./xenoboard start` to build and run. Stop an existing service before starting a second copy.

```sh
systemctl --user status xenoboard
journalctl --user -u xenoboard
systemctl --user stop xenoboard
./desktop/launch
```

| Environment variable | Launcher default |
| --- | --- |
| XENO_WORKSPACE | Project root |
| XENO_DATA_DIR | $XDG_DATA_HOME/xenoboard or ~/.local/share/xenoboard |
| XENO_CODEX | codex on PATH |
| ASPNETCORE_URLS | http://localhost:5180 |

Use absolute paths for overrides. The desktop launcher targets the default port. See [architecture.md](architecture.md) for storage and recovery.

## Verification

After building, run the automated tests with disposable data and a local CLI fixture.

```sh
./xenoboard test
(cd tests && npx playwright install chromium --only-shell)
npm --prefix tests run browser
```

To test the actual signed-in account, start XenoBoard and run `node scripts/verify-live.mjs`. This intentionally spends Codex quota and approves a writable delegated task for a temporary Git project. It verifies that a real agent edits code and runs tests in a detached worktree while the original repository stays clean. It leaves the run history and worktree for inspection.

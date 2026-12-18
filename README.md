# XenoBoard

XenoBoard is a single-user development dashboard. The Angular client talks to an ASP.NET Core service on loopback. The service dispatches tasks to local provider runtimes and stores profiles, transcripts, execution settings and reported usage in SQLite. A browser tab can close without cancelling work.

## Open the command center

On this KDE installation, launch **XenoBoard** from the desktop or application menu. The launcher starts the user service if needed and opens [Mission control](http://localhost:5180) in the default browser. No terminal is needed for ordinary runs.

1. Select **Project** and browse to a trusted project, or enter an absolute path. Hidden folders can be entered by path.
2. Select a profile in the network or choose **XENO** for automatic delegation. Use **Agents** to create or edit reusable instructions.
3. Set each agent’s provider under **Agents → Edit**, then choose its model and reasoning effort under **Runtime** and save. Overview and Workspace keep temporary selections per agent. Use **Edit defaults** to save those choices to the profile. XENO uses each worker’s saved settings, including the provider default when the model is blank. Its coordinator has a separate selector.
4. Describe the task. Profiles start with Read-only as their default. Set a profile's default under **Agents → Edit → Controls**. Each Workspace-write run requires approval for its selected directory or worktree. Direct edits change the selected directory. Cancellation does not undo writes.
5. Open a run to view conversation and terminal events, reported token counts, linked jobs, or process controls. Run details show the model reported by the runtime. When the runtime omits its model, the label identifies the requested model or an unreported provider default. The CLI publishes agent messages and command events as they become available. Command output can arrive together at command completion. The terminal is a transcript. **Continue** resumes a recorded Claude session in its original directory when supported. Otherwise it drafts a fresh run with editable excerpts from the previous prompt and response. It selects the existing worktree when available. It does not restore hidden session state.

**XENO** plans in read-only mode and assigns up to four tasks with optional dependencies to distinct profiles. A workspace-write approval lists the profiles that may write. XENO requests write access for implementation assignments and uses read-only access for review and inspection. Each run shows its effective permissions. **Tasks dispatched** means the planner queued its assignments. **Delivered** records accepted project work through run confirmation, task review, or applying a worktree patch.

**Git worktrees** require a Git project root with a commit. Each isolated job starts at committed HEAD, excluding uncommitted and untracked files. Its detached worktree stays on disk under the data directory in `worktrees/<run-id>`. Review changes at the path shown in run details. Changes are never merged automatically. Deleting history leaves worktrees intact. After saving the changes you want, use Git's normal worktree management to remove clean worktrees.

## Connect a provider

Open **Providers → Connect**. Use the official sign-in command below, or launch native login in Konsole from the wizard when available. **Test connection** refreshes installation and local authentication checks without submitting a prompt. It cannot confirm quota or model entitlements. Restart the user service if its PATH has changed.

| Provider | Setup on this desktop | Scope |
| --- | --- | --- |
| [Codex](https://developers.openai.com/codex/cli/) | `npm install -g @openai/codex`, then `codex login` | Read-only or approved workspace edits and tests |
| [Claude Code](https://code.claude.com/docs/en/setup) | Install the unmodified CLI 2.1.248+ from the linked guide, run `claude auth login`, then `claude auth status` | Restricted file tools, session continuation and optional USD budget. No shell |
| [Gemini CLI](https://geminicli.com/docs/get-started/authentication/) | `npm install -g @google/gemini-cli`, then `gemini` and sign in | Read-only preview |
| [GitHub Copilot CLI](https://docs.github.com/en/copilot/how-tos/copilot-cli/set-up-copilot-cli/authenticate-copilot-cli) | `npm install -g @github/copilot`, then `copilot login` | Read-only preview |
| [Kimi CLI](https://moonshotai.github.io/kimi-cli/en/reference/kimi-command.html) | `uv tool install kimi-cli`, then `kimi login` | Read-only preview for the Python CLI |
| [Ollama](https://docs.ollama.com/capabilities/tool-calling) | Start `ollama serve`, then `ollama pull qwen3:8b` and select a local model reporting tool support | Local list, read and approved file replacement tools. No shell or native session |

Claude, Gemini and Copilot accept your own supported key in the wizard. The server writes keys to the desktop Secret Service through `secret-tool`. A locked or missing keyring blocks key storage. Disconnect removes only that key. Use each native CLI to manage its own login. Never enter session cookies or OAuth credentials. The Claude subscription flow stays in the unmodified CLI. Preview runtimes require Linux Bubblewrap and a home under /home. Their local login state is unknown. A headless CLI or organizational policy can still prevent execution. Model aliases are suggestions where a live catalog is unavailable. MCP access requires an operator allowlist and a per-profile grant. Skills are additional instructions.

**Handoffs** send the prior public result and a bounded review patch where available to the receiving provider. Review source and destination before sharing project data. The timeline links dependent runs. Failed or cancelled predecessors block dependent work. Review a completed writable worktree with **Review changes**. Approval applies a matching text patch to a clean source checkout without committing. Changed patches, conflicting edits, sensitive files and oversized patches require fresh or manual review.

## Operation and limits

- Four jobs can execute concurrently by default, with room for 32 queued and running jobs combined. Direct writes to the same project path run serially. Set global and provider limits from 1 to 16 under **Providers → Execution limits**. Lower limits affect future starts.
- Pause and resume use Linux process-group signals when setsid is available. Pausing holds a worker and does not pause the profile timeout (15 minutes by default) or guarantee remote inference stops. Cancelling terminates local execution. Restart submits a fresh job with the same options and current profile, with new approval for writes.
- The dashboard shows active jobs plus the 100 most recent finished jobs. Token counts come from CLI events. Cached input is included in input. Missing counts are unknown. Usage is limited to the jobs shown and is not an account bill. CPU and RAM are host-wide Linux counters.
- Restarting the service interrupts unfinished runs. Check for active work first. Removing a profile preserves run history.
- Use a trusted single-user machine. The API checks loopback and browser origin but has no user authentication. Local applications can access the API, including approval requests. Each write grant expires after two minutes, is single-use and is bound to the task, profile, project and execution options. A coordinator grant covers the selected roster.
- Only run trusted projects with trusted profiles. Provider capabilities and the selected permission mode control writes. Read-only does not ensure confidentiality. A model may see workspace content and command output. Prompts, messages and terminal logs can contain sensitive data. SQLite stores them unencrypted. Protect the data directory and stop the service before backing it up.

## Install or rebuild

Use Linux, Node 26 with npm, .NET SDK 10, Git and a supported provider runtime. Authenticate each CLI using its official sign-in flow. The launcher checks PATH plus `~/.dotnet` and `~/.local/bin`.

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
| XENO_CODEX, XENO_CLAUDE, XENO_GEMINI, XENO_COPILOT, XENO_KIMI | Corresponding CLI on PATH, or set absolute executable paths |
| XENO_OLLAMA_PORT | 11434 on IPv4 loopback |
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

## Development workspace

- **Workspace** follows live runs and opens saved sessions. Search or export the transcript, inspect tools and command output, or expand the session to fullscreen. Older runs retain their recorded text but may lack structured events. No provider accepts arbitrary keyboard input into a running process through this interface.
- **Tasks** saves work before dispatch. Assign an agent, set dependencies and priority, then launch when prerequisites are complete. Board, list and graph share the same project records. Priority describes the card and does not preempt running jobs. Review successful writes separately from accepting a patch.
- **Messages** shows assignments, progress, handoffs and public messages. Addressed notes enter the recipient's next prompt. Messages never launch jobs. Project limits bound delegation depth, executions per plan and agent messages per run.
- **Memory** stores editable project notes. Up to three matching entries (including eligible instructions) and the last three direct notes are included as untrusted context, with each body limited to 500 characters. Keep secrets out of shared notes.
- **Review** compares project changes and isolated worktrees. Check command output and exit codes for test evidence. Reopen the diff if it changed before approving. Patch approval and task completion are independent.
- **Providers** distinguishes runtime detection from execution evidence. Live verification is scoped to this service process. Missing token counts and quota windows mean the runtime did not report them.

### Trusted MCP servers

Only grant access to independently trusted, read-only tools. XenoBoard validates catalog syntax and the approved configuration. It cannot establish what a server actually does. It does not install servers or probe them during setup.

For the KDE user service, run `systemctl --user edit xenoboard` and adapt this example to an existing local server. Omit credentials.

```ini
[Service]
Environment='XENO_MCP_SERVERS=[{"name":"docs","url":"http://127.0.0.1:9000/mcp","tools":["lookup"]}]'
```

After active jobs finish, run `systemctl --user restart xenoboard`. Open **MCP**, select a Claude Code profile with default tools, inspect the exact endpoints and tools, and explicitly approve the selection. Changes to the catalog invalidate earlier grants. Revoke access on the same page. Stop any already running session separately.

## Extensions

Open **Extensions** to browse the catalog or a provider marketplace. Select the installation format before inspecting a source. Use **Add extension** for a public GitHub repository, local folder, optional subdirectory or a single SKILL.md. Review what will reach the model. Treat instructions as untrusted input and omit credentials. Marketplace imports follow supported GitHub sources and their pinned commit when provided.

Each approval covers the displayed package digest. Installation, updates and rollback leave the package disabled. Enable and assign it to an individual profile, a project or all compatible workers. XENO applies assignments to each worker separately. Check for updates manually. Reimport uploaded files to update them. Rollback restores the previous snapshot once. Removing a managed extension leaves external files, existing profiles and prior sessions alone. Detection checks common local provider caches and skill directories. A detected file does not establish that a provider enabled it.

Portable skills use reviewed Markdown as task context. Native skills packages use isolated Codex, Claude Code or Gemini installation directories and verify the installed Markdown before storing it in SQLite. Copilot uses a per-run plugin directory. Claude also receives a per-run directory. Execution includes the instructions in the worker prompt, with existing sandbox and tool restrictions. XenoBoard does not modify the signed-in user's global plugin store. Arbitrary plugin programs, commands, dependencies, linked resources and provider hooks are excluded. Large instruction sets use more context and may exceed a model's limits.

Supported custom folders include the following formats.

- **agent.json** takes `{"name":"QA","role":"Reviewer","instructions":"Review the patch","provider":"codex","access":"read-only"}`. Optional fields include model, effort and defaultPermission. **team.json** takes a name and an array of these profiles in roles. The Teams tab also saves editable presets. Create profiles separately.
- **xenoboard.json** takes `{"name":"Checklist","beforeTask":"console.log('Report tests run.')"}`. Explicitly trusted JavaScript runs before a worker in a Linux Bubblewrap sandbox with Node permission controls. It receives no task data. Only its bounded standard output becomes guidance. Each new script version needs approval.
- **.mcp.json** can refer to one operator-approved loopback HTTP server by name and exact URL. Only individual Claude profiles with default tools are eligible. Use **MCP → Revoke all** to clear the profile's grants and MCP assignments. XenoBoard does not provision server binaries or bridges. The catalog entries for Context7, Playwright, GitHub, Roblox Studio and Blender require separately configured endpoints.

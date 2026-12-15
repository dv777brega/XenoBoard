# XenoBoard architecture

A local ASP.NET Core process serves the Angular application and JSON API from the same origin. Closing the browser leaves the dispatcher and its jobs running. The server reads host CPU and memory counters separately from the run history.

## Execution and permissions

Each submitted job captures an agent profile and creates an IAgentProvider session. Editing the profile changes future submissions. Four workers by default share a queue with a combined capacity of 32 queued and executing jobs. In-place writes to the same project path run serially. With Git isolation enabled, each worker gets a separate detached worktree based on HEAD. Uncommitted changes in the source directory do not carry over. The recorded worktree path helps the user inspect changes after completion.

Read-only is the default. The server checks a short-lived, single-use approval before accepting a writable task. It stores the selected project, model, reasoning effort, isolation flag and write scope with the run. The approval token stays in memory. Restarting a writable job requires a fresh approval.

The XENO coordinator runs a read-only planning step. It receives a roster of names, IDs and roles and returns structured assignments for up to four distinct profiles. The dispatcher validates the assignments against the roster, available queue capacity and current profiles. Each child records its parent ID and inherits the requested execution settings. A completed planning job means the plan was dispatched. Each child has independent output, status and controls.

## Lifecycle and updates

| Current state | Allowed next states |
| --- | --- |
| Queued | Running, cancelled, or failed during restart recovery |
| Running | Paused, completed, failed, or cancelled |
| Paused | Running, cancelled, failed, or completed if the process finished during pause |
| Completed, failed, cancelled | No further transitions |

On supported Linux installations the dispatcher can suspend and continue the CLI process group. A paused job still occupies a worker. Cancellation preserves the latest stored partial output. Each database transition checks the previous state in the same SQL statement, so late worker events cannot overwrite a cancelled job. On startup the server marks unfinished jobs failed. Inspect the filesystem and results before resubmitting because earlier attempts may already have changed files or consumed quota.

The server updates a run's message text, terminal transcript and available token counts together. A missing count remains null. Cached input is a subset of input. Each successful write increments a process-local revision. The server checks that revision every 200 ms for each connection to `/api/events` and sends refresh notifications over server-sent events. The client can then fetch the current dashboard using the ETag from its previous snapshot. The database retains the latest saved state for each job, without a separate log of every intermediate update.

## SQLite and recovery

The launcher sets `XENO_DATA_DIR` as documented in [README.md](README.md). Starting the server binary directly without that variable uses a `data` directory beside the binary. An exclusive `.lock` file handle prevents competing servers from running recovery against the same store. The operating system releases this handle on exit. The file can remain in place.

A singleton store serializes access to one SQLite connection with write-ahead logging and foreign key enforcement. The server releases the database lock before waiting for CLI output. SQLite's `user_version` identifies the schema. Initialization, migration and recovery run inside one transaction.

* Version 1 created `agents` and `runs`. A partial unique index enforces distinct active profile names using SQLite's NOCASE collation, which folds ASCII letters. Removing a profile archives its row and leaves past runs accessible. Active jobs prevent profile removal.
* Version 2 rebuilds `runs` to support paused jobs, execution settings, parent relationships, command output and usage. The migration copies existing IDs, row order, timestamps, prompts and results. Legacy project and model settings are empty and usage is unknown. A reserved hidden profile supplies the foreign key for XENO. A parent with active children cannot be deleted. Deleting a finished parent leaves finished children intact and clears their parent links.

The dashboard includes all active jobs and the latest 100 terminal jobs in reverse insertion order. Older jobs remain on disk. The database contains plaintext prompts, results, terminal output, paths and instructions, including archived profiles. Keep the data directory outside served files. Stop the process before backing up or restoring the entire directory, including SQLite WAL files and any worktrees. Restoring a database snapshot cannot resume an interrupted CLI process.

* Version 3 adds agent provider settings, run session identifiers and predecessor IDs, and persistent global and per-provider concurrency. Previous profiles and runs default to Codex.

## Provider execution

ProviderRegistry caches local probes for 30 seconds. A manual test refreshes the cache. The dispatcher validates capabilities, holds an immutable roster for planning and checks each child against its own provider. Providers emit public message and tool snapshots, including optional token fields. Authentication material stays outside the run contract. Native continuation requires the same provider, profile and working directory.

A plan may depend only on earlier assignments. Manual dependencies must belong to the same project. Handoffs contain bounded public output and patch excerpts, never the private event stream. Rate limits defer that provider. Only new read-only jobs without published progress can retry automatically, at most twice. Paused jobs count against the limits.

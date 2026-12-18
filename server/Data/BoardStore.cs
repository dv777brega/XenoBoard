using Microsoft.Data.Sqlite;
using System.Globalization;
using System.Text.Json;

namespace XenoBoard.Data;

public sealed record Agent(string Id, string Name, string Role, string Instructions, string Color,
    string Provider = "codex", string Model = "", string Effort = "", string Avatar = "", string Skills = "",
    string Mcp = "", string Tools = "default", string Access = "ask", int Minutes = 15, decimal? Budget = null,
    string DefaultPermission = "read-only");
public sealed record Concurrency(int Global, Dictionary<string, int> Providers);
public sealed record Run(string Id, string AgentId, string Prompt, string Status, string Output,
    string Error, string CreatedAt, string? StartedAt, string? FinishedAt,
    string Project = "", string Model = "", string Effort = "", bool Writable = false, bool Isolate = false,
    string? ParentId = null,
    string Terminal = "", long? InputTokens = null, long? CachedInputTokens = null,
    long? OutputTokens = null, string? Worktree = null,
    string Provider = "codex", string? SessionId = null, string DependsOn = "", string Events = "[]",
    string PermissionWarning = "", string? DeliveredAt = null, string? ReportedModel = null)
{
    internal static string PermissionFor(string agentId, bool writable) => writable && agentId != "xeno" ? "workspace-write" : "read-only";
    internal static string OutcomeFor(string agentId, string status, bool delivered) =>
        status != "completed" ? "" : delivered ? "delivered" : agentId == "xeno" ? "delegated" : "finished";
    public string EffectivePermission => PermissionFor(AgentId, Writable);
    public string Outcome => OutcomeFor(AgentId, Status, DeliveredAt != null);
}

public sealed partial class BoardStore : IDisposable
{
    private readonly object gate = new();
    private readonly FileStream lease;
    private readonly SqliteConnection db;
    private long revision;
    public long Revision => Interlocked.Read(ref revision);

    public BoardStore()
    {
        var path = Environment.GetEnvironmentVariable("XENO_DATA_DIR");
        if (string.IsNullOrWhiteSpace(path))
            path = Path.Combine(AppContext.BaseDirectory, "data");

        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(path);
        else
            Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        // A second server must never mark another server's active work as interrupted.
        lease = File.Open(Path.Combine(path, ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(path, "xenoboard.db"),
            ForeignKeys = true,
            Pooling = false
        }.ToString());
        try
        {
            db.Open();
            Execute("PRAGMA journal_mode=WAL");
            using var transaction = db.BeginTransaction();
            using var setup = db.CreateCommand();
            setup.Transaction = transaction;
            setup.CommandText = "PRAGMA user_version";
            var version = Convert.ToInt32(setup.ExecuteScalar());
            if (version is < 0 or > 7)
                throw new InvalidOperationException($"Unsupported XenoBoard database version {version}.");
            if (version == 0)
            {
                setup.CommandText = Schema;
                setup.ExecuteNonQuery();
            }
            if (version < 2)
            {
                setup.CommandText = UpgradeToV2;
                setup.ExecuteNonQuery();
            }

            if (version < 3)
            {
                setup.CommandText = UpgradeToV3;
                setup.ExecuteNonQuery();
            }
            if (version < 4)
            {
                setup.CommandText = UpgradeToV4;
                setup.ExecuteNonQuery();
            }
            if (version < 5)
            {
                setup.CommandText = UpgradeToV5;
                setup.ExecuteNonQuery();
            }
            if (version < 6)
            {
                setup.CommandText = "ALTER TABLE runs ADD COLUMN reported_model TEXT; PRAGMA user_version=6;";
                setup.ExecuteNonQuery();
            }
            if (version < 7)
            {
                setup.CommandText = UpgradeExtensions;
                setup.ExecuteNonQuery();
            }
            setup.CommandText = """
                UPDATE runs SET status='failed', error='Server restarted before the run finished.',
                    finished_at=$now WHERE status IN ('queued','running','paused')
                """;
            setup.Parameters.AddWithValue("$now", Now());
            setup.ExecuteNonQuery();
            transaction.Commit();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public Concurrency Limits() => Query("SELECT global_limit,provider_limits FROM concurrency", r =>
        new Concurrency(r.GetInt32(0), JsonSerializer.Deserialize<Dictionary<string, int>>(r.GetString(1))!)).Single();

    public void SaveLimits(Concurrency limits) => Execute("""
        UPDATE concurrency SET global_limit=$global,provider_limits=$providers
        """, ("$global", limits.Global), ("$providers", JsonSerializer.Serialize(limits.Providers)));

    public List<Agent> Agents() => Query("""
        SELECT id,name,role,instructions,color,provider,model,effort,avatar,skills,mcp,tools,access,minutes,budget,default_permission
        FROM agents WHERE archived=0 ORDER BY rowid
        """, ReadAgent);

    public Agent? GetAgent(string id) => Query("""
        SELECT id,name,role,instructions,color,provider,model,effort,avatar,skills,mcp,tools,access,minutes,budget,default_permission
        FROM agents WHERE (archived=0 OR id='xeno') AND id=$id
        """, ReadAgent, ("$id", id)).SingleOrDefault();

    public bool SaveAgent(Agent agent) => agent.Id != "xeno" && Execute("""
        INSERT INTO agents(id,name,role,instructions,color,provider,model,effort,avatar,skills,mcp,tools,access,minutes,budget,default_permission)
        VALUES($id,$name,$role,$instructions,$color,$provider,$model,$effort,$avatar,$skills,$mcp,$tools,$access,$minutes,$budget,$permission)
        ON CONFLICT(id) DO UPDATE SET name=$name,role=$role,instructions=$instructions,color=$color,
            provider=$provider,model=$model,effort=$effort,avatar=$avatar,skills=$skills,mcp=$mcp,
            tools=$tools,access=$access,minutes=$minutes,budget=$budget,default_permission=$permission
            WHERE archived=0 AND NOT EXISTS (
                SELECT 1 FROM agents WHERE name=$name AND archived=0 AND id!=$id)
        ON CONFLICT DO NOTHING
        """, ("$id", agent.Id), ("$name", agent.Name), ("$role", agent.Role),
        ("$instructions", agent.Instructions), ("$color", agent.Color),
        ("$provider", agent.Provider), ("$model", agent.Model), ("$effort", agent.Effort), ("$avatar", agent.Avatar),
        ("$skills", agent.Skills), ("$mcp", agent.Mcp), ("$tools", agent.Tools), ("$access", agent.Access),
        ("$minutes", agent.Minutes), ("$budget", agent.Budget), ("$permission", agent.DefaultPermission));

    public bool DeleteAgent(string id) => Execute("""
        UPDATE agents SET archived=1 WHERE id=$id AND archived=0 AND NOT EXISTS (
            SELECT 1 FROM runs WHERE agent_id=$id AND status IN ('queued','running','paused'))
        """, ("$id", id));

    // Publish the entire plan atomically so a failed insert cannot release partial assignments.
    public void InsertRuns(IReadOnlyList<Run> jobs)
    {
        lock (gate)
        {
            using var transaction = db.BeginTransaction();
            foreach (var run in jobs)
            {
                using var command = Command("""
                    INSERT INTO runs(id,agent_id,prompt,created_at,project,model,effort,writable,isolate,parent_id,
                        provider,session_id,depends_on,permission_warning)
                    SELECT $id,id,$prompt,$created,$project,$model,$effort,$write,$isolate,$parent,$provider,$session,$depends,$warning
                    FROM agents WHERE id=$agent AND (archived=0 OR id='xeno')
                        AND ($parent IS NULL OR EXISTS (
                            SELECT 1 FROM runs WHERE id=$parent AND agent_id='xeno' AND status IN ('running','paused')
                                AND project=$project AND isolate=$isolate AND ($write=0 OR writable=1)))
                    """, [("$id", run.Id), ("$prompt", run.Prompt), ("$created", run.CreatedAt),
                    ("$agent", run.AgentId), ("$project", run.Project), ("$model", run.Model), ("$effort", run.Effort),
                    ("$write", run.Writable), ("$isolate", run.Isolate), ("$parent", run.ParentId),
                    ("$provider", run.Provider), ("$session", run.SessionId), ("$depends", run.DependsOn),
                    ("$warning", run.PermissionWarning)]);
                command.Transaction = transaction;
                if (command.ExecuteNonQuery() != 1)
                    throw new InvalidOperationException("Agent or coordinator unavailable.");
            }
            transaction.Commit();
            Interlocked.Increment(ref revision);
        }
    }

    private const string SelectRun = """
        SELECT id,agent_id,prompt,status,output,error,created_at,started_at,finished_at,
               project,model,effort,writable,isolate,parent_id,terminal,input_tokens,cached_input_tokens,output_tokens,worktree,
               provider,session_id,depends_on,events,permission_warning,delivered_at,reported_model
        FROM runs
        """ + " ";

    public List<Run> Runs(int limit = 100) => Query(SelectRun + """
        WHERE rowid IN (
            SELECT rowid FROM runs WHERE status IN ('queued','running','paused')
            UNION
            SELECT rowid FROM (
                SELECT rowid FROM runs WHERE status NOT IN ('queued','running','paused')
                ORDER BY rowid DESC LIMIT $limit
            )
        ) ORDER BY rowid DESC
        """, ReadRun, ("$limit", limit));

    public Run? GetRun(string id) => Query(SelectRun + """
        WHERE id=$id
        """, ReadRun, ("$id", id)).SingleOrDefault();

    public string? RunStatus(string id) => Query("SELECT status FROM runs WHERE id=$id", r => r.GetString(0), ("$id", id)).SingleOrDefault();

    public Run? SessionRun(string sessionId) => Query(SelectRun + """
        WHERE session_id=$session ORDER BY rowid DESC LIMIT 1
        """, ReadRun, ("$session", sessionId)).SingleOrDefault();

    public bool Backoff(string id, string reason) => Execute("""
        UPDATE runs SET status='queued', started_at=NULL, session_id=NULL, error=$reason WHERE id=$id AND status='running'
        """, ("$reason", reason), ("$id", id));

    public bool FailPending(string id, string reason) => Execute("""
        UPDATE runs SET status='failed', finished_at=$now, error=$reason WHERE id=$id AND status='queued'
        """, ("$reason", reason), ("$now", Now()), ("$id", id));

    public bool StartRun(string id) => Execute("""
        UPDATE runs SET status='running',started_at=$now,error='' WHERE id=$id AND status='queued'
        """, ("$now", Now()), ("$id", id));

    public bool PauseRun(string id) => Execute("""
        UPDATE runs SET status='paused' WHERE id=$id AND status='running'
        """, ("$id", id));

    public bool ResumeRun(string id) => Execute("""
        UPDATE runs SET status='running' WHERE id=$id AND status='paused'
        """, ("$id", id));

    public bool SetWorktree(string id, string worktree) => Execute("""
        UPDATE runs SET worktree=$worktree WHERE id=$id AND status IN ('queued','running','paused')
        """, ("$worktree", worktree), ("$id", id));

    public bool SetProgress(string id, string output, string terminal, long? inputTokens,
        long? cachedInputTokens, long? outputTokens, string? sessionId, string events, string? reportedModel) => Execute("""
        UPDATE runs SET output=$output,terminal=$terminal,input_tokens=COALESCE($input,input_tokens),
            cached_input_tokens=COALESCE($cached,cached_input_tokens),output_tokens=COALESCE($generated,output_tokens),
            session_id=COALESCE($session,session_id),events=$events,reported_model=COALESCE($model,reported_model)
        WHERE id=$id AND status IN ('running','paused')
        """, ("$output", output), ("$terminal", terminal), ("$input", inputTokens),
        ("$cached", cachedInputTokens), ("$generated", outputTokens), ("$session", sessionId), ("$events", events),
        ("$model", reportedModel), ("$id", id));

    public bool FinishRun(string id, string status, string output, string error, string? permissionWarning = null)
    {
        if (status is not ("completed" or "failed" or "cancelled"))
            throw new ArgumentException("Expected a terminal status.", nameof(status));
        return Execute("""
            UPDATE runs SET status=$status,output=$output,error=$error,finished_at=$now,
                permission_warning=COALESCE($warning,permission_warning)
            WHERE id=$id AND status IN ('running','paused')
            """, ("$status", status), ("$output", output), ("$error", error), ("$warning", permissionWarning), ("$now", Now()), ("$id", id));
    }

    public bool CancelRun(string id) => Execute("""
        UPDATE runs SET status='cancelled',finished_at=$now WHERE id=$id AND status IN ('queued','running','paused')
        """, ("$now", Now()), ("$id", id));

    const string DeliveryEligible = """
        status='completed' AND writable=1 AND (agent_id<>'xeno' OR (
            EXISTS (SELECT 1 FROM runs worker WHERE worker.parent_id=runs.id AND worker.writable=1)
            AND NOT EXISTS (SELECT 1 FROM runs worker WHERE worker.parent_id=runs.id AND worker.status<>'completed')
        ))
        """;

    public bool ConfirmDelivery(string id) => Execute($"""
        UPDATE runs SET delivered_at=COALESCE(delivered_at,$now) WHERE id=$id AND {DeliveryEligible}
        """, ("$now", Now()), ("$id", id));

    public bool HasUnfinishedDelegates(string id) => Query("""
        SELECT 1 FROM runs WHERE parent_id=$id AND status<>'completed' LIMIT 1
        """, r => r.GetInt32(0), ("$id", id)).Count > 0;

    public bool DeleteRun(string id) => Execute("""
        DELETE FROM runs WHERE id=$id AND status NOT IN ('queued','running','paused')
            AND NOT EXISTS (SELECT 1 FROM runs WHERE status IN ('queued','running','paused')
                AND (parent_id=$id OR instr(',' || depends_on || ',', ',' || $id || ',')>0))
        """, ("$id", id));

    private static string Now() => DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
    private static Agent ReadAgent(SqliteDataReader r) => new(r.GetString(0), r.GetString(1), r.GetString(2),
        r.GetString(3), r.GetString(4), r.GetString(5), r.GetString(6), r.GetString(7), r.GetString(8),
        r.GetString(9), r.GetString(10), r.GetString(11), r.GetString(12), r.GetInt32(13),
        r.IsDBNull(14) ? null : r.GetDecimal(14), r.GetString(15));
    private static Run ReadRun(SqliteDataReader r) => new(r.GetString(0), r.GetString(1), r.GetString(2),
        r.GetString(3), r.GetString(4), r.GetString(5), r.GetString(6),
        r.IsDBNull(7) ? null : r.GetString(7), r.IsDBNull(8) ? null : r.GetString(8),
        r.GetString(9), r.GetString(10), r.GetString(11), r.GetBoolean(12), r.GetBoolean(13),
        r.IsDBNull(14) ? null : r.GetString(14), r.GetString(15), r.IsDBNull(16) ? null : r.GetInt64(16),
        r.IsDBNull(17) ? null : r.GetInt64(17), r.IsDBNull(18) ? null : r.GetInt64(18),
        r.IsDBNull(19) ? null : r.GetString(19), r.GetString(20),
        r.IsDBNull(21) ? null : r.GetString(21), r.GetString(22), r.GetString(23), r.GetString(24),
        r.IsDBNull(25) ? null : r.GetString(25), r.IsDBNull(26) ? null : r.GetString(26));

    private SqliteCommand Command(string sql, (string Key, object? Value)[] parameters)
    {
        var command = db.CreateCommand();
        command.CommandText = sql;
        foreach (var (key, value) in parameters)
            command.Parameters.AddWithValue(key, value ?? DBNull.Value);
        return command;
    }

    private bool Execute(string sql, params (string, object?)[] parameters)
    {
        lock (gate)
        {
            using var command = Command(sql, parameters);
            if (command.ExecuteNonQuery() <= 0) return false;
            Interlocked.Increment(ref revision);
            return true;
        }
    }

    private List<T> Query<T>(string sql, Func<SqliteDataReader, T> read, params (string, object?)[] parameters)
    {
        lock (gate)
        {
            using var command = Command(sql, parameters);
            using var reader = command.ExecuteReader();
            var items = new List<T>();
            while (reader.Read())
                items.Add(read(reader));
            return items;
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            db.Dispose();
            lease.Dispose();
        }
    }

    private const string Schema = """
        CREATE TABLE agents (
            id TEXT PRIMARY KEY NOT NULL,
            name TEXT COLLATE NOCASE NOT NULL,
            role TEXT NOT NULL,
            instructions TEXT NOT NULL,
            color TEXT NOT NULL,
            archived INTEGER NOT NULL DEFAULT 0 CHECK (archived IN (0,1))
        );
        CREATE UNIQUE INDEX active_names ON agents(name) WHERE archived=0;

        CREATE TABLE runs (
            id TEXT PRIMARY KEY NOT NULL,
            agent_id TEXT NOT NULL REFERENCES agents(id),
            prompt TEXT NOT NULL,
            status TEXT NOT NULL DEFAULT 'queued'
                CHECK (status IN ('queued','running','completed','failed','cancelled')),
            output TEXT NOT NULL DEFAULT '',
            error TEXT NOT NULL DEFAULT '',
            created_at TEXT NOT NULL,
            started_at TEXT,
            finished_at TEXT,
            CHECK ((finished_at IS NULL) = (status IN ('queued','running')))
        );
        CREATE INDEX active_runs ON runs(agent_id) WHERE status IN ('queued','running');

        INSERT INTO agents(id,name,role,instructions,color) VALUES
            ('architect','ARCHITECT','System architecture',
             'Analyze system boundaries, data models and dependencies. Explain design tradeoffs and migration risks.','#a78bfa'),
            ('phantom','PHANTOM','Frontend design',
             'Focus on interface design, responsive layouts, accessibility and maintainable UI components.','#22d3ee'),
            ('nexus','NEXUS','Backend services',
             'Focus on API contracts, backend logic, reliable integrations and operational failure modes.','#34d399'),
            ('sentinel','SENTINEL','Security & testing',
             'Review for regressions, defensive security and performance. Prioritize reproducible findings and targeted tests.','#fbbf24');
        PRAGMA user_version=1;
        """;

    // Rebuild the table to extend the original status CHECK constraint. Carry over rowid
    // explicitly because the dashboard uses insertion order to break timestamp ties.
    private const string UpgradeToV2 = """
        ALTER TABLE runs RENAME TO old_runs;
        CREATE TABLE runs (
            id TEXT PRIMARY KEY NOT NULL,
            agent_id TEXT NOT NULL REFERENCES agents(id),
            prompt TEXT NOT NULL,
            status TEXT NOT NULL DEFAULT 'queued'
                CHECK (status IN ('queued','running','paused','completed','failed','cancelled')),
            output TEXT NOT NULL DEFAULT '',
            error TEXT NOT NULL DEFAULT '',
            created_at TEXT NOT NULL,
            started_at TEXT,
            finished_at TEXT,
            project TEXT NOT NULL DEFAULT '',
            model TEXT NOT NULL DEFAULT '',
            effort TEXT NOT NULL DEFAULT '',
            isolate INTEGER NOT NULL DEFAULT 0 CHECK (isolate IN (0,1)),
            writable INTEGER NOT NULL DEFAULT 0 CHECK (writable IN (0,1)),
            parent_id TEXT REFERENCES runs(id) ON DELETE SET NULL,
            terminal TEXT NOT NULL DEFAULT '',
            input_tokens INTEGER CHECK (input_tokens>=0),
            cached_input_tokens INTEGER CHECK (cached_input_tokens>=0),
            output_tokens INTEGER CHECK (output_tokens>=0),
            worktree TEXT,
            CHECK ((finished_at IS NULL) = (status IN ('queued','running','paused')))
        );
        INSERT INTO runs(rowid,id,agent_id,prompt,status,output,error,created_at,started_at,finished_at)
            SELECT rowid,id,agent_id,prompt,status,output,error,created_at,started_at,finished_at FROM old_runs;
        DROP TABLE old_runs;
        CREATE INDEX active_runs ON runs(agent_id) WHERE status IN ('queued','running','paused');
        CREATE INDEX run_children ON runs(parent_id) WHERE parent_id IS NOT NULL;
        INSERT INTO agents(id,name,role,instructions,color,archived) VALUES
            ('xeno','XENO','Coordinator','Coordinate the team and synthesize the results.','#a78bfa',1);
        PRAGMA user_version=2;
        """;

    private const string UpgradeToV3 = """
        ALTER TABLE agents ADD COLUMN provider TEXT NOT NULL DEFAULT 'codex';
        ALTER TABLE agents ADD COLUMN model TEXT NOT NULL DEFAULT '';
        ALTER TABLE agents ADD COLUMN effort TEXT NOT NULL DEFAULT '';
        ALTER TABLE agents ADD COLUMN avatar TEXT NOT NULL DEFAULT '';
        ALTER TABLE agents ADD COLUMN skills TEXT NOT NULL DEFAULT '';
        ALTER TABLE agents ADD COLUMN mcp TEXT NOT NULL DEFAULT '';
        ALTER TABLE agents ADD COLUMN tools TEXT NOT NULL DEFAULT 'default';
        ALTER TABLE agents ADD COLUMN access TEXT NOT NULL DEFAULT 'ask';
        ALTER TABLE agents ADD COLUMN minutes INTEGER NOT NULL DEFAULT 15 CHECK(minutes>0);
        ALTER TABLE agents ADD COLUMN budget TEXT;
        ALTER TABLE runs ADD COLUMN provider TEXT NOT NULL DEFAULT 'codex';
        ALTER TABLE runs ADD COLUMN session_id TEXT;
        ALTER TABLE runs ADD COLUMN depends_on TEXT NOT NULL DEFAULT '';
        CREATE INDEX run_sessions ON runs(session_id) WHERE session_id IS NOT NULL;
        CREATE TABLE concurrency (
            singleton INTEGER PRIMARY KEY CHECK(singleton=1),
            global_limit INTEGER NOT NULL CHECK(global_limit BETWEEN 1 AND 16),
            provider_limits TEXT NOT NULL
        );
        INSERT INTO concurrency VALUES(1,4,'{}');
        PRAGMA user_version=3;
        """;
}

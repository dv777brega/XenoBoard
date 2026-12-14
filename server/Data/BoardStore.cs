using Microsoft.Data.Sqlite;
using System.Globalization;

namespace XenoBoard.Data;

public sealed record Agent(string Id, string Name, string Role, string Instructions, string Color);
public sealed record Run(string Id, string AgentId, string Prompt, string Status, string Output,
    string Error, string CreatedAt, string? StartedAt, string? FinishedAt,
    string Project = "", string Model = "", string Effort = "", bool Writable = false, bool Isolate = false,
    string? ParentId = null,
    string Terminal = "", long? InputTokens = null, long? CachedInputTokens = null,
    long? OutputTokens = null, string? Worktree = null);

public sealed class BoardStore : IDisposable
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
            if (version is < 0 or > 2)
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

    public List<Agent> Agents() => Query("""
        SELECT id,name,role,instructions,color FROM agents WHERE archived=0 ORDER BY rowid
        """, ReadAgent);

    public Agent? GetAgent(string id) => Query("""
        SELECT id,name,role,instructions,color FROM agents WHERE (archived=0 OR id='xeno') AND id=$id
        """, ReadAgent, ("$id", id)).SingleOrDefault();

    public bool SaveAgent(Agent agent) => agent.Id != "xeno" && Execute("""
        INSERT INTO agents(id,name,role,instructions,color) VALUES($id,$name,$role,$instructions,$color)
        ON CONFLICT(id) DO UPDATE SET name=$name,role=$role,instructions=$instructions,color=$color
            WHERE archived=0 AND NOT EXISTS (
                SELECT 1 FROM agents WHERE name=$name AND archived=0 AND id!=$id)
        ON CONFLICT DO NOTHING
        """, ("$id", agent.Id), ("$name", agent.Name), ("$role", agent.Role),
        ("$instructions", agent.Instructions), ("$color", agent.Color));

    public bool DeleteAgent(string id) => Execute("""
        UPDATE agents SET archived=1 WHERE id=$id AND archived=0 AND NOT EXISTS (
            SELECT 1 FROM runs WHERE agent_id=$id AND status IN ('queued','running','paused'))
        """, ("$id", id));

    public Run CreateRun(string agentId, string prompt, string project = "", string model = "",
        string effort = "", bool writable = false, bool isolate = false, string? parentId = null)
    {
        var run = new Run(Guid.NewGuid().ToString("N"), agentId, prompt, "queued", "", "", Now(), null, null,
            project, model, effort, writable, isolate, parentId);
        if (!Execute("""
            INSERT INTO runs(id,agent_id,prompt,created_at,project,model,effort,writable,isolate,parent_id)
            SELECT $id,id,$prompt,$created,$project,$model,$effort,$write,$isolate,$parent
            FROM agents WHERE id=$agent
                AND (archived=0 OR id='xeno')
                AND ($parent IS NULL OR EXISTS (
                    SELECT 1 FROM runs WHERE id=$parent AND agent_id='xeno' AND status IN ('queued','running','paused')))
            """, ("$id", run.Id), ("$prompt", prompt), ("$created", run.CreatedAt), ("$agent", agentId),
            ("$project", project), ("$model", model), ("$effort", effort), ("$write", writable),
            ("$isolate", isolate), ("$parent", parentId)))
            throw new InvalidOperationException("Agent or coordinator unavailable.");
        return run;
    }

    private const string SelectRun = """
        SELECT id,agent_id,prompt,status,output,error,created_at,started_at,finished_at,
               project,model,effort,writable,isolate,parent_id,terminal,input_tokens,cached_input_tokens,output_tokens,worktree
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

    public bool StartRun(string id) => Execute("""
        UPDATE runs SET status='running',started_at=$now WHERE id=$id AND status='queued'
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
        long? cachedInputTokens, long? outputTokens) => Execute("""
        UPDATE runs SET output=$output,terminal=$terminal,input_tokens=COALESCE($input,input_tokens),
            cached_input_tokens=COALESCE($cached,cached_input_tokens),output_tokens=COALESCE($generated,output_tokens)
        WHERE id=$id AND status IN ('running','paused')
        """, ("$output", output), ("$terminal", terminal), ("$input", inputTokens),
        ("$cached", cachedInputTokens), ("$generated", outputTokens), ("$id", id));

    public bool FinishRun(string id, string status, string output, string error)
    {
        if (status is not ("completed" or "failed" or "cancelled"))
            throw new ArgumentException("Expected a terminal status.", nameof(status));
        return Execute("""
            UPDATE runs SET status=$status,output=$output,error=$error,finished_at=$now
            WHERE id=$id AND status IN ('running','paused')
            """, ("$status", status), ("$output", output), ("$error", error), ("$now", Now()), ("$id", id));
    }

    public bool CancelRun(string id) => Execute("""
        UPDATE runs SET status='cancelled',finished_at=$now WHERE id=$id AND status IN ('queued','running','paused')
        """, ("$now", Now()), ("$id", id));

    public bool DeleteRun(string id) => Execute("""
        DELETE FROM runs WHERE id=$id AND status NOT IN ('queued','running','paused')
            AND NOT EXISTS (SELECT 1 FROM runs WHERE parent_id=$id AND status IN ('queued','running','paused'))
        """, ("$id", id));

    private static string Now() => DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
    private static Agent ReadAgent(SqliteDataReader r) => new(r.GetString(0), r.GetString(1), r.GetString(2),
        r.GetString(3), r.GetString(4));
    private static Run ReadRun(SqliteDataReader r) => new(r.GetString(0), r.GetString(1), r.GetString(2),
        r.GetString(3), r.GetString(4), r.GetString(5), r.GetString(6),
        r.IsDBNull(7) ? null : r.GetString(7), r.IsDBNull(8) ? null : r.GetString(8),
        r.GetString(9), r.GetString(10), r.GetString(11), r.GetBoolean(12), r.GetBoolean(13),
        r.IsDBNull(14) ? null : r.GetString(14), r.GetString(15), r.IsDBNull(16) ? null : r.GetInt64(16),
        r.IsDBNull(17) ? null : r.GetInt64(17), r.IsDBNull(18) ? null : r.GetInt64(18),
        r.IsDBNull(19) ? null : r.GetString(19));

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
}

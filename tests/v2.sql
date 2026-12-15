-- Database fixture frozen at Phase 2 before the provider migration.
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

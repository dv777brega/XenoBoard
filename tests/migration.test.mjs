import assert from 'node:assert/strict'
import { readFile } from 'node:fs/promises'
import { join } from 'node:path'
import { DatabaseSync } from 'node:sqlite'
import test from 'node:test'
import { startServer } from './server.mjs'

test('Phase 2 migration preserves active and archived profiles, run history and reported usage', async t => {
  const schema = await readFile(new URL('./v2.sql', import.meta.url), 'utf8')
  const filename = data => join(data, 'xenoboard.db')
  const { origin, restart, data } = await startServer(t, { setup({data}) {
    const db = new DatabaseSync(filename(data))
    try {
      db.exec(schema)
      db.exec(`
        INSERT INTO agents VALUES ('qa', 'Test Ω', 'Reviewer', 'A saved role', '#a12345', 0);
        UPDATE agents SET archived=1 WHERE id='architect';
        INSERT INTO runs (id, agent_id, prompt, status, created_at, finished_at)
          VALUES ('plan','xeno','delegate','completed','2026-01-01','2026-01-01');
        INSERT INTO runs (id, agent_id, prompt, status, created_at, finished_at, parent_id, output,
          terminal, input_tokens, cached_input_tokens, output_tokens, project, model, effort, writable)
          VALUES ('task','architect','review','completed','2026-01-01','2026-01-01','plan','done',
            'tested',123,11,22,'/example','test','low',1);
        INSERT INTO runs (id, agent_id, prompt, status, created_at)
          VALUES ('suspended','qa','old task','paused','2026-01-01');
      `)
    } finally {
      db.close()
    }
  }})
  const read = () => fetch(origin + '/api/dashboard').then(r => r.json())
  const {agents, runs} = await read()
  assert.ok(!agents.some(a => a.id === 'architect'))
  const saved = agents.find(a => a.id === 'qa')
  assert.equal(saved.name, 'Test Ω')
  assert.equal(saved.instructions, 'A saved role')
  assert.equal(saved.provider, 'codex')
  assert.equal(saved.defaultPermission, 'read-only')
  assert.deepEqual(runs.map(r => r.id), ['suspended', 'task', 'plan'])
  assert.equal(runs[0].status, 'failed')
  const task = runs[1]
  for (const [key, value] of Object.entries({agentId: 'architect', parentId: 'plan', provider: 'codex',
    output: 'done', terminal: 'tested', inputTokens: 123, cachedInputTokens: 11, outputTokens: 22,
    project: '/example', model: 'test', effort: 'low', writable: true,
    effectivePermission: 'workspace-write', outcome: 'finished'})) assert.equal(task[key], value, key)
  assert.equal(runs[2].effectivePermission, 'read-only')
  assert.equal(runs[2].outcome, 'delegated')
  await restart()
  assert.deepEqual((await read()).runs, runs)
  const db = new DatabaseSync(filename(data), {readOnly: true})
  try {
    assert.ok(db.prepare('PRAGMA user_version').get().user_version > 2)
    assert.equal(db.prepare('PRAGMA integrity_check').get().integrity_check, 'ok')
    assert.deepEqual(db.prepare('PRAGMA foreign_key_check').all(), [])
    assert.equal(db.prepare("SELECT archived FROM agents WHERE id='architect'").get().archived, 1)
  } finally {
    db.close()
  }
})

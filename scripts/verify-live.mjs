// Opt-in live test. Requires a running local XenoBoard server, Git, Node and an authenticated CLI.
// Creates a dedicated Git repository and preserves its worktree for inspection.
import { mkdtemp, writeFile, readFile } from 'node:fs/promises';
import { execFileSync } from 'node:child_process';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { setTimeout as delay } from 'node:timers/promises';
import assert from 'node:assert/strict';

const url = 'http://localhost:5180/api/';
async function api(path, body) {
  const response = await fetch(
    url + path,
    body
      ? {
          method: 'POST',
          headers: { 'Content-Type': 'application/json' },
          body: JSON.stringify(body),
        }
      : {},
  );
  const data = await response.json();
  if (!response.ok) throw new Error(data.error);
  return data;
}

const { models } = await api('system');
const board = await api('dashboard');
assert.ok(board.codex.available, board.codex.message);
assert.ok(
  board.agents.some((agent) => agent.id === 'nexus'),
  'Built-in NEXUS profile is required',
);
const project = await mkdtemp(join(tmpdir(), 'xenoboard-live-'));
console.log('Test repository', project);
const git = (...args) => execFileSync('git', args, { cwd: project, encoding: 'utf8' });
git('init', '-q');
const starter = 'export function add(a,b){return a-b}\n';
await writeFile(join(project, 'math.mjs'), starter);
git('add', 'math.mjs');
git(
  '-c',
  'user.name=XenoBoard',
  '-c',
  'user.email=verification@example.invalid',
  'commit',
  '-qm',
  'Test fixture',
);
const model = models.find((m) => m.efforts.includes('low'));
const task = {
  agentId: 'xeno',
  project,
  writable: true,
  isolate: true,
  model: model?.id ?? '',
  effort: model ? 'low' : '',
  prompt:
    'Delegate exactly one task to nexus. In this disposable project only, correct add in math.mjs to perform addition. Create math.test.mjs with a Node built-in test checking add(2,3) equals 5. Run node --test math.test.mjs, report its result and do not commit. Do not touch any other paths.',
};
const { approval } = await api('approval', task);
const parent = await api('runs', { ...task, approval });
const seen = new Map();
let child;
for (let i = 0; i < 480; i++) {
  await delay(1000);
  const { runs } = await api('dashboard');
  const related = runs.filter((r) => r.id === parent.id || r.parentId === parent.id);
  for (const run of related) {
    const state = [run.status, run.output.length, run.terminal.length].join(' ');
    if (seen.get(run.id) !== state) {
      console.log(run.agentId, run.id, state, run.inputTokens, run.outputTokens);
      seen.set(run.id, state);
    }
    if (['failed', 'cancelled'].includes(run.status)) throw new Error(run.error || run.status);
  }
  child = related.find((r) => r.parentId === parent.id && r.status === 'completed');
  if (child) break;
}
assert.ok(child?.worktree, 'Did not receive a completed isolated task');
assert.equal(child.agentId, 'nexus');
assert.equal(await readFile(join(project, 'math.mjs'), 'utf8'), starter);
assert.equal(git('status', '--porcelain'), '');
assert.notEqual(await readFile(join(child.worktree, 'math.mjs'), 'utf8'), starter);
assert.match(child.terminal, /node --test/);
assert.match(child.terminal, /\[exit 0\]/);
assert.match(await readFile(join(child.worktree, 'math.test.mjs'), 'utf8'), /node:test/);
console.log('Worktree', child.worktree);
console.log(child.output);
console.log(child.terminal);
console.log('Verified delegated execution, edits and clean original repository.');

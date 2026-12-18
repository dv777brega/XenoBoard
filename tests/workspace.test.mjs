import assert from 'node:assert/strict'
import test from 'node:test'
import { join } from 'node:path'
import { setup } from './server.mjs'

async function workspace(t) {
  const server = await setup(t)
  const project = server.workspace
  const hub = (path = project) => server.request('hub?project=' + encodeURIComponent(path))
  return {...server, project, hub, other:join(project, 'src')}
}

test('task dependencies require completed runs and reject cycles, duplicates and project changes', async t => {
  const {request, project, other, submit, wait, hub, restart} = await workspace(t)
  const input = {project, agentId:'architect', prompt:'Inspect', title:'Draft', priority:'high'}
  const parent = await request('tasks', 201, input)
  const dependent = {...input, title:'Check', prompt:'Verify', dependencies:parent.id}
  const child = await request('tasks', 201, dependent)
  for (const patch of [{project:other}, {dependencies:parent.id + ',' + parent.id}, {priority:'unknown'}])
    await request('tasks', 400, {...dependent, ...patch})
  await request('tasks/' + parent.id, 400, {...input, dependencies:child.id}, 'PUT')
  await request('tasks/' + parent.id + '/stage', 400, {status:'completed'})
  const job = {...dependent, taskId:child.id}
  await request('runs', 409, job)
  await request('runs', 409, {...input, taskId:parent.id, prompt:'changed'})
  const run = await wait((await submit({...input, taskId:parent.id})).id)
  assert.ok(JSON.parse(run.events).some(e => e.type === 'command' && e.text.includes('echo fixture')))
  assert.doesNotMatch(run.events, /private reasoning|privacyCheck/)
  await request('runs', 409, job)
  const done = await wait((await submit({...job, dependsOn:run.id})).id)
  await restart()
  const {tasks, history, messages} = await hub()
  assert.equal(tasks.find(x => x.id === child.id).runId, done.id)
  for (const status of ['queued','running','completed'])
    assert.ok(history.some(h => h.taskId === child.id && h.status === status && h.runId === done.id))
  assert.ok(messages.some(m => m.runId === done.id && m.kind === 'completion'))
  assert.deepEqual((await hub(other)).tasks, [])
})

test('writable tasks bind approval to one task and require review before completion', async t => {
  const {request, project, submit, wait, hub, restart} = await workspace(t)
  const input = {project, agentId:'architect', prompt:'TEST_WRITE', title:'Edit', writable:true}
  const {id} = await request('tasks', 201, input)
  const job = {...input, taskId:id}
  const stage = 'tasks/' + id + '/stage'
  await request(stage, 200, {status:'awaiting approval'})
  await request('runs', 400, job)
  const grant = await request('approval', 200, job)
  await request('runs', 400, {...input, ...grant})
  const run = await wait((await submit({...job, ...await request('approval', 200, job)})).id)
  const reviewing = (await hub()).tasks[0]
  assert.equal(reviewing.status, 'reviewing')
  assert.equal(reviewing.effectivePermission, 'workspace-write')
  assert.equal(reviewing.outcome, 'finished')
  const accepted = await request(stage, 200, {status:'completed'})
  assert.equal(accepted.status, 'completed')
  assert.equal(accepted.outcome, 'delivered')
  await restart()
  assert.equal((await request('runs/' + run.id)).outcome, 'delivered')
  assert.equal((await hub()).tasks[0].outcome, 'delivered')
})

test('messages, memory attribution, targeted context and project limits survive restart', async t => {
  const {request, project, other, submit, wait, hub, restart} = await workspace(t)
  const limits = {depth:0, executions:2, messages:1}
  for (const patch of [{depth:2}, {executions:0}, {messages:101}])
    await request('hub/limits', 400, {project, ...limits, ...patch}, 'PUT')
  await request('hub/limits', 200, {project, ...limits}, 'PUT')
  await request('runs', 409, {project, agentId:'xeno', prompt:'Plan'})
  const note = {project, category:'decision', title:'Orchid', text:'draft'}
  const {id} = await request('memory', 201, note)
  await request('memory/' + id, 200, {...note, text:'saved detail'}, 'PUT')
  await request('memory', 201, {...note, project:other, text:'excluded detail'})
  const message = {project, kind:'question', to:'architect', text:'targeted detail'}
  const posted = await request('messages', 200, {...message, from:'sentinel'})
  assert.equal(posted.from, 'user')
  await request('messages', 200, {...message, to:'sentinel', text:'excluded detail'})
  await restart()
  assert.deepEqual((await hub()).limits, limits)
  assert.equal((await hub(other)).limits.depth, 1)
  const run = await wait((await submit({project, agentId:'architect', prompt:'TEST_CONTEXT Orchid'})).id)
  const notes = (await hub()).messages.filter(m => m.kind === 'question' && m.runId === run.id)
  assert.deepEqual(notes.map(m => [m.from, m.text]), [['architect','first']])
  const summary = {...note, runId:run.id, text:run.output}
  assert.equal((await request('memory', 201, summary)).source, 'architect')
  assert.equal((await request('memory', 201, {...summary, text:'edited'})).source, 'user')
  await request('memory', 400, {...summary, project:other})
  await request('messages', 400, {...message, project:other, runId:run.id})
  await request('memory/' + id, 204, undefined, 'DELETE')
  assert.ok(!(await hub()).memory.some(m => m.id === id))
})

test('workspace endpoints enforce origin, content type, project and credential checks', async t => {
  const {request, project, hub} = await workspace(t)
  const note = {project, category:'decision', title:'Note', text:'hello'}
  await request('memory', 403, note, 'POST', {Origin:'https://example.invalid'})
  await request('memory', 415, note, 'POST', {'Content-Type':'text/plain'})
  await request('hub?project=relative', 400)
  await request('messages', 400, {project, kind:'review', to:'unknown', text:'bad'})
  const text = 'sk-ant-api03-' + 'secretcheck'.repeat(8)
  await request('memory', 400, {...note, text})
  await request('messages', 400, {project, kind:'question', to:'architect', text})
  await request('tasks', 400, {project, title:'Task', prompt:text, agentId:'architect'})
  const state = await hub()
  assert.deepEqual([state.memory, state.messages, state.tasks], [[], [], []])
})

test('plan execution budget counts the coordinator and rejects the whole over-budget plan', async t => {
  const {project, request, submit, wait} = await workspace(t)
  await request('hub/limits', 200, {project, depth:1, executions:2, messages:10}, 'PUT')
  const parent = await submit({project, agentId:'xeno', prompt:'Plan a two-step review'})
  const failed = await wait(parent.id, 'failed')
  assert.match(failed.error, /delegation limits/)
  assert.deepEqual((await request('dashboard')).runs.map(r => r.id), [parent.id])
})

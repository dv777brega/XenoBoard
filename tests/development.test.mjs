import assert from 'node:assert/strict'
import { existsSync } from 'node:fs'
import { readFile, unlink } from 'node:fs/promises'
import { join } from 'node:path'
import test from 'node:test'
import { startServer, until } from './server.mjs'

test('development sessions', async t => {
  const { origin, workspace, restart } = await startServer(t)
  const api = origin + '/api/'
  const send = (path, body, method = 'POST') => fetch(api + path, {
    method, headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body)
  })
  const read = async (response, expected) => {
    const text = await response.text()
    assert.equal(response.status, expected, response.url + ' returned ' + response.status + ': ' + text.slice(0, 300))
    return text && JSON.parse(text)
  }
  const get = async path => read(await fetch(api + path), 200)
  const post = async (path, body, status = 204) => read(await send(path, body), status)
  const approve = async job => ({...job, ...await post('approval', job, 200)})
  const submit = job => post('runs', job, 201)
  const inspect = id => get('runs/' + id)
  const wait = (id, check) => until(async () => {
    const run = await inspect(id)
    if (check(run)) return run
    assert.ok(!run.finishedAt, 'Unexpected terminal state ' + JSON.stringify(run).slice(0, 750))
  })
  const finished = id => wait(id, r => r.status === 'completed')
  const task = {agentId: 'architect', prompt: 'TEST_MODEL', project: workspace, model: 'test', effort: 'low'}
  const writable = {...task, prompt: 'TEST_MODEL TEST_WRITE', writable: true, isolate: true}

  await t.test('system telemetry, model cache and project browsing', async () => {
    const system = await get('system')
    assert.equal(system.workspace, workspace)
    assert.equal(typeof system.canPause, 'boolean')
    assert.ok(system.ramUsedBytes > 0 && system.ramUsedBytes <= system.ramTotalBytes)
    assert.ok(system.models.some(m => m.id === 'test' && m.efforts.includes('low')))
    const cpu = await until(async () => {
      const {cpuPercent} = await get('system')
      return cpuPercent !== null && {cpuPercent}
    })
    assert.ok(cpu.cpuPercent >= 0 && cpu.cpuPercent <= 100)
    const project = await get('projects')
    assert.equal(project.path, workspace)
    assert.equal(project.git, true)
    assert.ok(project.directories.includes(join(workspace, 'src')))
    const nested = await get('projects?path=' + encodeURIComponent(join(workspace, 'src')))
    assert.equal(nested.parent, workspace)
    for (const patch of [{project: 'relative'}, {project: join(workspace, 'absent')},
      {model: 'unknown-model'}, {effort: 'unknown-effort'}]) {
      await post('runs', {...task, ...patch}, 400)
    }
  })

  await t.test('profile updates persist and change subsequent instructions', async () => {
    const {id, ...profile} = await get('agents/architect')
    const updated = {...profile, instructions: 'TEST_INSTRUCTIONS'}
    await read(await send('agents/' + id, updated, 'PUT'), 200)
    await restart()
    assert.deepEqual(await get('agents/' + id), {id, ...updated})
    const run = await submit({...task, prompt: 'TEST_MODEL TEST_PROMPT'})
    assert.equal((await finished(run.id)).output, 'Received instructions and prompt')
  })

  await t.test('writable approval is required and bound to the requested scope', async () => {
    await post('runs', writable, 400)
    for (const patch of [{agentId: 'sentinel'}, {prompt: 'other'}, {project: join(workspace, 'src')},
      {isolate: false}, {effort: ''}, {model: '', effort: ''}]) {
      const approved = await approve(writable)
      assert.ok(approved.approval)
      await post('runs', {...approved, ...patch}, 400)
    }
    await post('approval', {...writable, project: '/', isolate: false}, 400)
    const {id, ...profile} = await get('agents/architect')
    for (const agentId of [id, 'xeno']) {
      const pending = await approve({...writable, agentId})
      await read(await send('agents/' + id, {...profile, role: 'Changed role'}, 'PUT'), 200)
      await post('runs', pending, 400)
      await read(await send('agents/' + id, profile, 'PUT'), 200)
    }
    const stale = await approve(writable)
    await restart()
    await post('runs', stale, 400)
    assert.ok(!(await get('dashboard')).runs.some(r => r.writable))
  })

  await t.test('concurrent approval reuse starts one isolated editing session', async () => {
    const approved = await approve(writable)
    const responses = await Promise.all([send('runs', approved), send('runs', approved)])
    assert.deepEqual(responses.map(r => r.status).sort(), [201, 400])
    const accepted = await responses.find(r => r.status === 201).json()
    const done = await finished(accepted.id)
    assert.equal(done.project, workspace)
    assert.ok(done.worktree && done.worktree !== workspace)
    assert.equal(done.output, 'Edited ' + done.worktree)
    assert.equal(await readFile(join(done.worktree, 'fixture.txt'), 'utf8'), 'Edited')
    assert.equal(existsSync(join(workspace, 'fixture.txt')), false)
    assert.ok(!JSON.stringify(await get('dashboard')).includes(approved.approval))
    await post('runs', approved, 400)
  })

  await t.test('direct writes to the same project serialize while reads continue', async () => {
    const direct = {...writable, isolate: false}
    const first = await submit(await approve({...direct, prompt: 'TEST_WRITE WAIT_FOR_CANCEL'}))
    await wait(first.id, r => r.output.startsWith('Ready '))
    const second = await submit(await approve(direct))
    try {
      await finished((await submit(task)).id)
      assert.equal((await inspect(second.id)).status, 'queued')
    } finally {
      await post('runs/' + first.id + '/cancel', {})
    }
    const completed = await finished(second.id)
    assert.equal(completed.output, 'Edited ' + workspace)
    assert.equal(await readFile(join(workspace, 'fixture.txt'), 'utf8'), 'Edited')
    await unlink(join(workspace, 'fixture.txt'))
  })

  await t.test('partial messages, terminal and real usage fields survive restart', async () => {
    const controller = new AbortController()
    const events = fetch(api + 'events', { signal: controller.signal })
    try {
      const {id} = await submit({...task, prompt: 'TEST_STREAM'})
      const partial = await wait(id, r => r.status === 'running' && r.output.includes('Partial output'))
      assert.match(partial.terminal, /echo fixture/)
      assert.match(partial.terminal, /fixture output/)
      assert.match(partial.terminal, /redacted/)
      assert.doesNotMatch(JSON.stringify(partial), /private reasoning|privacyCheck/)
      const response = await events
      assert.match(response.headers.get('content-type'), /text\/event-stream/)
      const reader = response.body.pipeThrough(new TextDecoderStream()).getReader()
      let stream = ''
      const timeout = setTimeout(() => controller.abort(), 3000)
      try {
        while ((stream.match(/data:\s*refresh/g) ?? []).length < 2) {
          const { value, done } = await reader.read()
          assert.equal(done, false)
          stream += value
        }
      } finally {
        clearTimeout(timeout)
      }
      const done = await finished(id)
      assert.match(done.output, /Final output/)
      assert.deepEqual([done.inputTokens, done.cachedInputTokens, done.outputTokens], [12, 4, 3])
      controller.abort()
      await restart()
      assert.deepEqual(await inspect(id), done)
    } finally {
      controller.abort()
    }
  })

  await t.test('pause and resume control the actual subprocess on Linux', async t => {
    if (!(await get('system')).canPause) return t.skip('Host does not support process suspension')
    const {id} = await submit({...task, prompt: 'WAIT_FOR_CANCEL'})
    const running = await wait(id, r => r.output.startsWith('Ready '))
    const pid = Number(running.output.slice(6))
    assert.ok(Number.isInteger(pid) && pid > 0)
    const stopped = async () => /^State:\s+T/m.test(await readFile('/proc/' + pid + '/status', 'utf8'))
    const control = action => 'runs/' + id + '/' + action
    await post(control('pause'), {})
    await until(stopped)
    assert.equal((await inspect(id)).status, 'paused')
    await post(control('pause'), {}, 409)
    await post(control('resume'), {})
    await until(async () => !(await stopped()))
    assert.equal((await inspect(id)).status, 'running')
    await post(control('pause'), {})
    await post(control('cancel'), {})
    await wait(id, r => r.status === 'cancelled')
    await until(() => !existsSync('/proc/' + pid))
  })

  await t.test('coordinator rejects recursive plans without starting partial work', async () => {
    const parent = await submit({...task, agentId: 'xeno', prompt: 'TEST_BAD_PLAN'})
    await wait(parent.id, r => r.status === 'failed')
    assert.ok(!(await get('dashboard')).runs.some(r => r.parentId === parent.id))
  })

  await t.test('queued delegation cannot execute changed profiles under an old grant', async () => {
    const limits = await get('limits')
    await read(await send('limits', {global: 2, providers: {}}, 'PUT'), 200)
    const blockers = await Promise.all([1, 2].map(() => submit({...task, prompt: 'WAIT_FOR_CANCEL'})))
    await Promise.all(blockers.map(r => wait(r.id, job => job.status === 'running')))
    const job = await submit(await approve({...writable, agentId: 'xeno'}))
    assert.equal((await inspect(job.id)).status, 'queued')
    const {id, ...profile} = await get('agents/sentinel')
    try {
      await read(await send('agents/' + id, {...profile, instructions: 'Changed'}, 'PUT'), 200)
      await Promise.all(blockers.map(r => post('runs/' + r.id + '/cancel', {})))
      await wait(job.id, r => r.status === 'failed')
      assert.ok(!(await get('dashboard')).runs.some(r => r.parentId === job.id))
    } finally {
      await read(await send('agents/' + id, profile, 'PUT'), 200)
      await read(await send('limits', limits, 'PUT'), 200)
    }
  })

  await t.test('coordinator delegates approved scope into distinct worktrees', async () => {
    const parent = await submit(await approve({...writable, agentId: 'xeno'}))
    await finished(parent.id)
    const children = (await get('dashboard')).runs.filter(r => r.parentId === parent.id)
    assert.deepEqual(children.map(r => r.agentId).sort(), ['architect', 'sentinel'])
    const jobs = await Promise.all(children.map(r => finished(r.id)))
    for (const child of jobs) {
      assert.equal(child.project, workspace)
      assert.equal(child.model, task.model)
      assert.equal(child.effort, task.effort)
      assert.ok(child.writable && child.isolate && child.worktree)
      assert.equal(await readFile(join(child.worktree, 'fixture.txt'), 'utf8'), 'Edited')
    }
    assert.notEqual(jobs[0].worktree, jobs[1].worktree)
    assert.equal(existsSync(join(workspace, 'fixture.txt')), false)
  })
})

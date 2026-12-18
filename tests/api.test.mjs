import assert from 'node:assert/strict'
import test from 'node:test'
import { startServer, until } from './server.mjs'

test('XenoBoard API', async t => {
  const { origin, restart } = await startServer(t)
  async function request(path, expected, body, headers = {}) {
    const method = body === undefined ? 'GET' : body === null ? 'DELETE' : 'POST'
    const response = await fetch(origin + '/api/' + path, {
      method, headers: { 'Content-Type': 'application/json', ...headers },
      body: body ? JSON.stringify(body) : undefined
    })
    const text = await response.text()
    assert.equal(response.status, expected, method + ' ' + path + ' returned ' + response.status + ' ' + text.slice(0, 200))
    if (expected === 204) return
    const value = JSON.parse(text)
    if (expected >= 400) assert.ok(value.error)
    return value
  }
  const dashboard = () => request('dashboard', 200)
  const agent = { name: 'QA', role: 'Reviewer', instructions: 'TEST_INSTRUCTIONS', color: '#abc123' }
  const run = (agentId, prompt) => request('runs', 201, { agentId, prompt })
  const waitFor = (id, status) => until(async () =>
    (await dashboard()).runs.find(r => r.id === id && r.status === status))
  const cancel = id => request('runs/' + id + '/cancel', 204, {})

  await t.test('fresh store, CLI login, origin checks and headers', async () => {
    const initial = await dashboard()
    assert.equal(initial.agents.length, 4)
    assert.equal(initial.runs.length, 0)
    assert.equal(initial.codex.available, true, initial.codex.message)
    const { headers } = await fetch(origin + '/api/dashboard')
    assert.equal(headers.get('cache-control'), 'no-store')
    assert.equal(headers.get('x-content-type-options'), 'nosniff')
    assert.match(headers.get('content-security-policy'), /frame-ancestors 'none'/)
    await request('agents', 403, agent, { Origin: 'https://example.org' })
    await request('agents', 415, agent, { 'Content-Type': 'text/plain' })
    await request('unknown', 404)
  })

  await t.test('validation does not enqueue invalid work', async () => {
    for (const invalid of [{name: ' '}, {role: 'x'.repeat(81)}, {color: 'red'}, {instructions: ''}]) {
      await request('agents', 400, { ...agent, ...invalid })
    }
    await request('runs', 404, { agentId: 'missing', prompt: 'test' })
    for (const prompt of ['', null, 'x'.repeat(8001), 'a\0b']) {
      await request('runs', 400, { agentId: 'missing', prompt })
    }
    assert.equal((await dashboard()).runs.length, 0)
  })

  await t.test('malformed and oversized requests do not mutate the store', async () => {
    for (const [body, expected] of [['{', 400], [JSON.stringify({ ...agent, role: 'x'.repeat(66000) }), 413]]) {
      const response = await fetch(origin + '/api/agents', {
        method: 'POST', headers: { 'Content-Type': 'application/json' }, body
      })
      assert.equal(response.status, expected)
      assert.doesNotMatch(await response.text(), /exception|stack trace|Program.cs/i)
    }
    assert.equal((await dashboard()).agents.length, 4)
  })

  const before = await fetch(origin + '/api/dashboard')
  const tag = before.headers.get('etag')
  await before.json()
  const poll = () => fetch(origin + '/api/dashboard', { headers: { 'If-None-Match': tag } })
  assert.ok(tag)
  assert.equal((await poll()).status, 304)
  const { id } = await request('agents', 201, agent)
  const changed = await poll()
  assert.equal(changed.status, 200)
  assert.notEqual(changed.headers.get('etag'), tag)
  await changed.json()
  await t.test('unique names, instruction delivery, JSON events and persistence', async () => {
    await request('agents', 409, agent)
    await request('agents', 409, { ...agent, name: ' qa ' })
    assert.deepEqual(await request('agents/' + id, 200), {
      id, ...agent, provider: 'codex', model: '', effort: '', avatar: '', skills: '', mcp: '',
      tools: 'default', access: 'ask', defaultPermission: 'read-only', minutes: 15, budget: null
    })
    const submitted = await run(id, 'TEST_PROMPT')
    const done = await waitFor(submitted.id, 'completed')
    assert.equal(done.output.trim(), 'Received instructions and prompt')
    assert.ok(Date.parse(done.startedAt) >= Date.parse(done.createdAt))
    assert.ok(Date.parse(done.finishedAt) >= Date.parse(done.startedAt))
    await request('runs/' + done.id + '/cancel', 409, {})
    await restart()
    assert.deepEqual(await waitFor(done.id, 'completed'), done)
    assert.ok((await dashboard()).agents.some(a => a.id === id))
    assert.deepEqual(await request('runs/' + done.id, 200), done)
    await request('runs/' + done.id, 204, null)
    await request('runs/' + done.id, 404, null)
    await request('runs/' + done.id, 404)
  })

  await t.test('CLI errors end in a failed state', async () => {
    const submitted = await run(id, 'TEST_FAILURE')
    const failed = await waitFor(submitted.id, 'failed')
    assert.ok(failed.error)
    assert.ok(failed.finishedAt)
    const event = await run(id, 'TEST_TURN_FAILED')
    const failedTurn = await waitFor(event.id, 'failed')
    assert.ok(failedTurn.error)
    assert.equal(failedTurn.output, '')
    assert.doesNotMatch(failedTurn.error, /private/)
  })

  await t.test('parallel workers, queued and running cancellation, deletion guards', async () => {
    // Exercise the original two-worker configuration explicitly. Fresh stores now default to four.
    const changed = await fetch(origin + '/api/limits', {
      method: 'PUT', headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ global: 2, providers: {} })
    })
    assert.ok(changed.ok)
    const first = await run(id, 'WAIT_FOR_CANCEL one')
    const second = await run(id, 'WAIT_FOR_CANCEL two')
    await Promise.all([first, second].map(r => waitFor(r.id, 'running')))
    const third = await run(id, 'WAIT_FOR_CANCEL three')
    await waitFor(third.id, 'queued')
    await request('agents/' + id, 409, null)
    await request('runs/' + first.id, 409, null)
    await cancel(third.id)
    await Promise.all([cancel(first.id), cancel(second.id)])
    for (const r of [first, second, third]) await waitFor(r.id, 'cancelled')
    const next = await run(id, 'one more')
    await waitFor(next.id, 'completed')
    await request('agents/' + id, 204, null)
    assert.ok(!(await dashboard()).agents.some(a => a.id === id))
  })

  await t.test('queue capacity and recovery of interrupted runs', async () => {
    const agentId = (await dashboard()).agents[0].id
    const batch = await Promise.all(Array.from({ length: 32 },
      (_, i) => run(agentId, 'WAIT_FOR_CANCEL ' + i)))
    await request('runs', 429, { agentId, prompt: 'over capacity' })
    const active = await until(async () => {
      const { runs } = await dashboard()
      return runs.filter(r => r.status === 'running').length === 2 && runs
    })
    const queued = active.filter(r => r.status === 'queued')
    assert.equal(queued.length, 30)
    await Promise.all(queued.map(r => cancel(r.id)))
    // Both workers are still occupied. Queued cancellations must free capacity immediately.
    batch.push(await run(agentId, 'WAIT_FOR_CANCEL replacement'))
    await restart()
    const { runs } = await dashboard()
    for (const job of batch) {
      const recovered = runs.find(r => r.id === job.id)
      assert.ok(['cancelled', 'failed'].includes(recovered.status))
      assert.ok(recovered.finishedAt)
    }
    await waitFor((await run(agentId, 'new task')).id, 'completed')
  })
})

test('missing CLI leaves the dashboard accessible and rejects submissions', async t => {
  const { origin } = await startServer(t, { missingCLI: true })
  const read = () => fetch(origin + '/api/dashboard').then(r => r.json())
  const { agents, codex } = await read()
  assert.equal(codex.available, false)
  const response = await fetch(origin + '/api/runs', {
    method: 'POST', headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ agentId: agents[0].id, prompt: 'test' })
  })
  assert.equal(response.status, 503)
  assert.ok((await response.json()).error)
  assert.equal((await read()).runs.length, 0)
})

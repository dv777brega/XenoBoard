import assert from 'node:assert/strict'
import { existsSync } from 'node:fs'
import { readFile, readdir, writeFile } from 'node:fs/promises'
import { join } from 'node:path'
import test from 'node:test'
import { setup as setupServer, until } from './server.mjs'

const agent = {
  name: 'Reviewer', role: 'Tester', color: '#abcdef', instructions: 'PROFILE_INSTRUCTIONS',
  provider: 'claude', avatar: 'QA', tools: 'files', access: 'ask', minutes: 2, budget: 1.25,
  skills: 'PROFILE_SKILL'
}

const setup = (t, options) => setupServer(t, {claude: true, ...options})

test('provider catalog and credential boundaries', async t => {
  const {request, root, restart, logs, data} = await setup(t)
  const providers = await request('providers')
  const byId = id => providers.find(p => p.id === id)
  for (const id of ['codex','claude','gemini','copilot','kimi','ollama']) {
    assert.ok(byId(id), id + ' missing')
    assert.ok(Array.isArray(byId(id).capabilities))
    assert.ok(Array.isArray(byId(id).models))
    assert.match(byId(id).docs, /^https:\/\//)
  }
  for (const id of ['gemini','copilot','kimi']) {
    assert.equal(byId(id).installed, false)
    assert.equal(byId(id).available, false)
  }
  const claude = byId('claude')
  assert.ok(claude.installed && claude.authenticated && claude.available)
  assert.match(claude.version, /2\.1\.341/)
  assert.ok(claude.capabilities.includes('resume'))
  assert.doesNotMatch(JSON.stringify(providers), /private@example/)
  const key = 'sk-ant-api03-' + 'secretcheck'.repeat(8)
  const connect = 'providers/claude/connect'
  await request(connect, 403, {key}, 'POST', {Origin: 'https://example.org'})
  const result = await request(connect, 503, {key})
  assert.ok(!JSON.stringify(result).includes(key))
  assert.ok(!logs().includes(key))
  for (const filename of (await readdir(data)).filter(f => f.startsWith('xenoboard.db'))) {
    assert.ok(!(await readFile(join(data, filename))).includes(key))
  }
  await writeFile(join(root,'signed-out'), '')
  const disconnected = await request('providers/claude/test', 200, {})
  assert.equal(disconnected.available, false)
  assert.equal(disconnected.authenticated, false)
  const {id} = await request('agents', 201, agent)
  await request('runs', 503, {agentId:id, prompt:'test'})
  assert.equal((await request('dashboard')).runs.length, 0)
  await restart()
  assert.equal((await request('agents/' + id)).provider, 'claude')
})

test('Claude Code provider protocol', async t => {
  const {request, submit, read, wait, stop, logs, restart, workspace, origin} = await setup(t)
  const saved = await request('agents', 201, agent)
  const job = {agentId:saved.id, project:workspace, prompt:'TEST_PROFILE TEST_STREAM'}
  await t.test('saved settings, partial messages, tool events and token accounting', async () => {
    await restart()
    const stored = await request('agents/' + saved.id)
    for (const [key,value] of Object.entries(agent)) assert.equal(stored[key], value, key)
    const run = await submit(job)
    await until(async () => {
      const partial = await read(run.id)
      assert.ok(!partial.finishedAt, JSON.stringify(partial))
      return partial.output && partial.terminal
    })
    const done = await wait(run.id)
    assert.equal(done.provider, 'claude')
    assert.match(done.sessionId, /^[0-9a-f-]{36}$/)
    assert.equal(done.output.trim(), 'Completed review')
    assert.match(done.terminal, /Read/)
    assert.ok(JSON.parse(done.events).some(e => e.type === 'tool' && e.name === 'Read' && e.path === 'README.md'))
    assert.doesNotMatch(JSON.stringify(done), /private reasoning|privacyCheck/)
    assert.equal(done.inputTokens, 18)
    assert.equal(done.cachedInputTokens, 5)
    assert.equal(done.outputTokens, 4)
    await restart()
    assert.deepEqual(await read(run.id), done)
    const next = {...job, prompt:'follow up', sessionId:done.sessionId}
    const continued = await wait((await submit(next)).id)
    assert.equal(continued.output, 'Session continued')
    assert.equal(continued.sessionId, done.sessionId)
    for (const change of [{project:join(workspace,'src')},{agentId:'architect'},{sessionId:'not-a-session'}]) {
      await request('runs', 400, {...next, ...change})
    }
  })
  await t.test('invalid profile settings and unauthorized writes are rejected', async () => {
    for (const invalid of [{provider:'unknown'}, {minutes:-1}, {tools:'shell'}, {access:'all'},
      {defaultPermission:'all'}, {defaultPermission:'workspace-write', access:'read-only'},
      {defaultPermission:'workspace-write', provider:'gemini', tools:'default', budget:null}]) {
      await request('agents', 400, {...agent, name:'Invalid', ...invalid})
    }
    const reader = await request('agents', 201, {...agent, name:'Reader', access:'read-only'})
    const write = {...job, agentId:reader.id, prompt:'TEST_EDIT', writable:true}
    await request('runs', 400, {...job, writable:true})
    await request('runs', 400, {...job, provider:'codex'})
    const approval = await fetchWithGrant(write)
    assert.equal(approval.status, 400)
    assert.match((await approval.json()).error, /restricted to read-only in its profile/)
    assert.ok(!existsSync(join(workspace,'addition.txt')))
  })
  async function fetchWithGrant(job) {
    const base = origin + '/api/'
    async function post(path, body) {
      return fetch(base + path, {method:'POST', headers:{'Content-Type':'application/json'}, body:JSON.stringify(body)})
    }
    const grant = await post('approval', job)
    if (!grant.ok) return grant
    return post('runs', {...job, ...await grant.json()})
  }
  await t.test('private diagnostics, leaked tokens and malformed output', async () => {
    const done = await wait((await submit({...job,prompt:'TEST_LEAK'})).id)
    assert.doesNotMatch(JSON.stringify(done) + logs(), /privacyCheckShouldNeverEscape/)
    const failed = await wait((await submit({...job,prompt:'TEST_BAD_JSON'})).id,'failed')
    assert.ok(failed.error)
    assert.doesNotMatch(failed.error, /deliberately malformed/)
  })
  await t.test('live subprocess cancellation releases the worker', async () => {
    const {id} = await submit({...job, prompt:'TEST_WAIT'})
    const pid = await until(async () => {
      const run = await read(id)
      assert.ok(!run.finishedAt)
      return Number(run.output.match(/Running (\d+)/)?.[1])
    })
    await stop(id)
    await wait(id,'cancelled')
    await until(() => !existsSync('/proc/' + pid))
  })
  await t.test('worktree review detects stale changes and only applies a confirmed patch', async () => {
    const response = await fetchWithGrant({...job,prompt:'TEST_EDIT',isolate:true,writable:true})
    assert.equal(response.status, 201)
    const done = await wait((await response.json()).id)
    assert.ok(done.worktree)
    const base = 'runs/' + done.id
    const path = join(workspace,'addition.txt')
    const review = await request(base + '/review')
    assert.ok(!review.conflict, review.reason)
    assert.match(review.diff, /addition.txt/)
    assert.ok(review.digest)
    await request(base + '/merge', 400, {digest:review.digest,confirm:false})
    assert.ok(!existsSync(path))
    await writeFile(join(done.worktree,'addition.txt'), 'changed\n')
    await request(base + '/merge', 409, {digest:review.digest,confirm:true})
    assert.ok(!existsSync(path))
    const updated = await request(base + '/review')
    await request(base + '/merge', 200, {digest:updated.digest,confirm:true})
    assert.equal((await request(base)).outcome, 'delivered')
    assert.equal(await readFile(path, 'utf8'), 'changed\n')
    assert.ok((await request(base + '/review')).conflict)
  })
})

test('profiles and delegated runs retain independent provider settings across restarts', async t => {
  const {request, submit, wait, restart} = await setup(t)
  const save = (profile) => request('agents/' + profile.id, 200, profile, 'PUT')
  const author = await save({...await request('agents/architect'), model:'second', effort:'high',
    instructions:'TEST_SECOND', defaultPermission:'workspace-write'})
  const reviewer = await save({...await request('agents/sentinel'), model:'test', effort:'low',
    instructions:'TEST_MODEL', access:'read-only'})
  const delegate = async () => {
    const plan = await wait((await submit({agentId:'xeno', prompt:'Inspect both', model:'test', effort:'low'})).id)
    const children = (await request('dashboard')).runs.filter(r => r.parentId === plan.id)
    assert.equal(children.length, 2)
    const results = await Promise.all(children.map(child => wait(child.id)))
    return Object.fromEntries(results.map(r => [r.agentId, r]))
  }
  await restart()
  assert.deepEqual(await request('agents/architect'), author)
  assert.deepEqual(await request('agents/sentinel'), reviewer)
  const same = await delegate()
  assert.equal(same.architect.reportedModel, 'second')
  assert.equal(same.architect.effectivePermission, 'read-only')
  assert.equal(same.sentinel.reportedModel, 'test')
  for (const patch of [{model:'sonnet'}, {effort:'low'}, {provider:'claude'}]) {
    await request('agents/architect', 400, {...author, ...patch}, 'PUT')
  }
  const claude = await save({...reviewer, provider:'claude', model:'sonnet', effort:'medium',
    instructions:'TEST_SONNET'})
  await restart()
  assert.deepEqual(await request('agents/sentinel'), claude)
  assert.deepEqual(await request('agents/architect'), author)
  await request('runs', 400, {agentId:'sentinel', prompt:'Review', model:'second'})
  const mixed = await delegate()
  assert.equal(mixed.architect.reportedModel, 'second')
  assert.equal(mixed.sentinel.provider, 'claude')
  assert.equal(mixed.sentinel.model, 'sonnet')
  assert.equal(mixed.sentinel.effort, 'medium')
  assert.equal(mixed.sentinel.reportedModel, 'sonnet-fixture-version')
  const direct = await wait((await submit({agentId:'sentinel', prompt:'TEST_SONNET'})).id)
  await save(reviewer)
  await restart()
  assert.deepEqual(await request('runs/' + direct.id), direct)
  assert.equal(direct.reportedModel, 'sonnet-fixture-version')
})

test('mixed-provider plans, handoffs, limits and retry', async t => {
  const { request, submit, wait, read, stop, restart, root, workspace } = await setup(t)
  await t.test('global and provider limits survive restarts and leave other providers available', async () => {
    assert.equal((await request('limits')).global, 4)
    const limits = {global: 3, providers: {claude: 1}}
    await request('limits', 400, {global: 0,providers:{}}, 'PUT')
    await request('limits', 400, {global: 1,providers:{claude:17}}, 'PUT')
    await request('limits', 200, limits, 'PUT')
    await restart()
    assert.deepEqual(await request('limits'), limits)
    await request('agents/sentinel', 200, {...agent,name:'SENTINEL'}, 'PUT')
    const job = {agentId:'sentinel',prompt:'TEST_WAIT'}
    const a = await submit(job)
    await wait(a.id, 'running')
    const b = await submit(job)
    try {
      await wait((await submit({agentId:'architect',prompt:'ordinary'})).id)
      assert.equal((await read(b.id)).status,'queued')
      await stop(a.id)
      await wait(b.id,'running')
    } finally {
      for (const id of [a.id,b.id]) if (!(await read(id)).finishedAt) await stop(id)
    }
  })
  await t.test('Codex assigns a Claude reviewer a public artifact from a completed predecessor', async () => {
    const parent = await wait((await submit({agentId:'xeno',provider:'codex',prompt:'TEST_MULTI'})).id)
    const children = (await request('dashboard')).runs.filter(r=>r.parentId===parent.id)
    assert.equal(children.length,2)
    const author=children.find(r=>r.provider==='codex')
    const reviewer=children.find(r=>r.provider==='claude')
    assert.equal(reviewer.dependsOn,author.id)
    const done=await wait(reviewer.id)
    assert.equal(done.output,'Completed review')
    assert.ok((await read(author.id)).finishedAt <= done.startedAt)
    await request('runs',400,{agentId:'sentinel',prompt:'test',dependsOn:author.id,project:join(workspace,'src')})
  })
  await t.test('Claude coordinator delegates a structured assignment to Codex',async()=>{
    const parent=await wait((await submit({agentId:'xeno',provider:'claude',prompt:'delegate'})).id)
    const child=(await request('dashboard')).runs.find(r=>r.parentId===parent.id)
    assert.equal(child.provider,'codex')
    await wait(child.id)
  })
  await t.test('rate-limited read retries once after backoff', async () => {
    const run=await submit({agentId:'sentinel',prompt:'TEST_LIMIT'})
    await wait(run.id)
    const attempts=(await readFile(join(root,'attempts'),'utf8')).trim().split('\n').map(Number)
    assert.equal(attempts.length,2)
    assert.ok(attempts[1]-attempts[0]>=1900)
  })
})

test('Ollama protocol restricts file tools to the selected project and granted permissions', async t => {
  const {createServer}=await import('node:http')
  let toolResults=[]
  const server=createServer(async (req,res)=>{
    res.setHeader('content-type','application/json')
    if (req.url==='/api/version') return res.end('{"version":"1.0.0"}')
    if (req.url==='/api/tags') return res.end('{"models":[{"name":"test:latest"}]}')
    if (req.url==='/api/show') return res.end('{"capabilities":["tools"]}')
    let body=''
    for await(const chunk of req) body+=chunk
    const {messages,model}=JSON.parse(body)
    assert.equal(model,'test:latest')
    toolResults=messages.filter(m=>m.role==='tool').map(m=>m.content)
    const calls=['../outside','link/test.txt','x.txt'].map(path=>({function:{name:'write_file',arguments:{path,content:'hello'}}}))
    const message=toolResults.length ? {content:'Finished'} : {tool_calls:calls}
    res.end(JSON.stringify({model,message,done:true,prompt_eval_count:20,eval_count:5})+'\n')
  })
  await new Promise(resolve=>server.listen(0,'127.0.0.1',resolve))
  t.after(()=>server.close())
  const {request,submit,wait,root,workspace}=await setup(t,{ollamaPort:server.address().port})
  const {symlink}=await import('node:fs/promises')
  await symlink(root,join(workspace,'link'))
  const {id}=await request('agents',201,{...agent,provider:'ollama',model:'test:latest',budget:null})
  const job={agentId:id,prompt:'test'}
  await wait((await submit(job)).id)
  assert.deepEqual(toolResults,Array(3).fill('Access denied.'))
  job.writable=true
  const grant=await request('approval',200,job)
  const run=await wait((await submit({...job,...grant})).id)
  assert.equal(run.output,'Finished')
  assert.equal(run.reportedModel,'test:latest')
  assert.equal(run.inputTokens,40)
  assert.deepEqual(toolResults,['Access denied.','Access denied.','Saved.'])
  assert.equal(await readFile(join(workspace,'x.txt'),'utf8'),'hello')
  assert.ok(!existsSync(join(root,'outside')) && !existsSync(join(root,'test.txt')))
})

test('MCP grants require explicit current consent and only enable named tools on the selected profile', async t => {
  const docs = {name:'docs', url:'http://127.0.0.1:8123/docs', tools:['lookup']}
  const {request, submit, wait, restart} = await setup(t, {mcp:[docs, {...docs, name:'other'}]})
  const {digest, servers} = await request('mcp')
  assert.deepEqual(servers[0], docs)
  const profile = {...agent, tools:'default'}
  const {id} = await request('agents', 201, profile)
  const grant = {agentId:id, digest, names:['docs'], confirm:true}
  for (const patch of [{confirm:false}, {digest:'old'}, {names:['unknown']}, {names:['docs','docs']}, {agentId:'architect'}])
    await request('mcp/grants', 400, {...grant, ...patch})
  await request('agents/' + id, 400, {...profile, mcp:digest + ':docs'}, 'PUT')
  await request('mcp/grants', 200, grant)
  await restart()
  await wait((await submit({agentId:id, prompt:'TEST_MCP'})).id)
  await request('mcp/grants', 200, {...grant, names:[]})
  await wait((await submit({agentId:id, prompt:'revoked'})).id)
})

test('invalid MCP configuration disables the catalog without disclosing operator input', async t => {
  const {request} = await setup(t, {mcp:[{name:'docs',url:'https://example.invalid',tools:['lookup'],command:'private'}]})
  const catalog = await request('mcp')
  assert.deepEqual(catalog.servers, [])
  assert.ok(catalog.error)
  assert.doesNotMatch(JSON.stringify(catalog), /private|example.invalid/)
})

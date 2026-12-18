import assert from 'node:assert/strict'
import { execFileSync, spawn } from 'node:child_process'
import { once } from 'node:events'
import { existsSync } from 'node:fs'
import { chmod, copyFile, mkdir, mkdtemp, rm, writeFile } from 'node:fs/promises'
import { createServer } from 'node:net'
import { homedir, tmpdir } from 'node:os'
import { dirname, join } from 'node:path'
import { setTimeout as delay } from 'node:timers/promises'

export async function until(check, timeout = 10000) {
  const end = Date.now() + timeout
  do {
    const result = await check()
    if (result) return result
    await delay(80)
  } while (Date.now() < end)
  throw new Error('Timed out waiting for ' + check)
}

export async function startServer(t, { missingCLI = false, claude = false, ollamaPort = 1, mcp = [], setup } = {}) {
  const root = await mkdtemp(join(tmpdir(), 'xenoboard-'))
  const data = join(root, 'data')
  await mkdir(data, {mode: 0o700})
  const workspace = join(root, 'project folder')
  await mkdir(join(workspace, 'src'), { recursive: true })
  await writeFile(join(workspace, 'README.md'), 'Baseline')
  const git = (...args) => execFileSync('git', args, {
    cwd: workspace, env: { HOME: root, PATH: process.env.PATH, GIT_CONFIG_NOSYSTEM: '1' }
  })
  git('init', '-q')
  git('add', 'README.md')
  git('-c', 'user.name=Test', '-c', 'user.email=test@example.invalid', 'commit', '-qm', 'baseline')
  await mkdir(join(root, '.codex'))
  await writeFile(join(root, '.codex', 'models_cache.json'), JSON.stringify({
    models: [
      {slug: 'test', visibility: 'list', supported_reasoning_levels: [{effort: 'low'}]},
      {slug: 'second', visibility: 'list', supported_reasoning_levels: [{effort: 'high'}]}
    ]
  }))
  const fixture = join(root, 'codex.mjs')
  await copyFile(new URL('./codex-fixture.mjs', import.meta.url), fixture)
  await chmod(fixture, 0o700)
  const claudePath = join(root, 'claude.mjs')
  if (claude) {
    await copyFile(new URL('./claude-fixture.mjs', import.meta.url), claudePath)
    await chmod(claudePath, 0o700)
  }
  if (setup) await setup({root, workspace, data})
  const socket = createServer()
  socket.listen(0, '127.0.0.1')
  await once(socket, 'listening')
  const origin = 'http://127.0.0.1:' + socket.address().port
  socket.close()
  await once(socket, 'close')

  const local = join(homedir(), '.dotnet', 'dotnet')
  const dotnet = process.env.DOTNET || (existsSync(local) ? local : 'dotnet')
  const config = process.env.CONFIGURATION || 'Release'
  const server = new URL('../server/', import.meta.url)
  const dll = 'bin/' + config + '/net10.0/XenoBoard.dll'
  if (!existsSync(new URL(dll, server))) throw new Error('Build server first with dotnet build server -c ' + config)
  let child, logs = ''
  async function stop() {
    if (child && child.exitCode === null && child.signalCode === null) {
      const exited = once(child, 'exit')
      child.kill()
      const timer = setTimeout(() => child.kill('SIGKILL'), 5000)
      try { await exited } finally { clearTimeout(timer) }
    }
  }
  async function restart() {
    await stop()
    child = spawn(dotnet, [dll], {
      cwd: server, stdio: ['ignore', 'pipe', 'pipe'],
      // Keep fixture processes isolated from the developer's CLI credentials and configuration.
      env: { XENO_MCP_SERVERS: JSON.stringify(mcp), XENO_OLLAMA_PORT: String(ollamaPort), HOME: root, PATH: dirname(process.execPath) + ':/usr/bin', LANG: 'C.UTF-8',
        XENO_DATA_DIR: data, XENO_WORKSPACE: workspace, XENO_CLAUDE: claudePath,
        XENO_GEMINI: join(root,'gemini'), XENO_COPILOT: join(root,'copilot'), XENO_KIMI: join(root,'kimi'),
        XENO_CODEX: missingCLI ? join(root, 'absent') : fixture, ASPNETCORE_URLS: origin }
    })
    for (const stream of [child.stdout, child.stderr]) stream.on('data', chunk => logs += chunk)
    await until(async () => {
      if (child.exitCode !== null) throw new Error(logs)
      return fetch(origin + '/api/dashboard').then(r => r.ok, () => false)
    }).catch(error => { throw new Error(logs, {cause: error}) })
  }
  t.after(async () => {
    await stop()
    await rm(root, { recursive: true, force: true })
  })
  await restart()
  return {origin, restart, workspace, root, data, logs: () => logs}
}

export async function setup(t, options) {
  const server = await startServer(t, options)
  const request = async (path, status = 200, body, method = body ? 'POST' : 'GET', headers = {}) => {
    const response = await fetch(server.origin + '/api/' + path, {
      method, headers: {'Content-Type': 'application/json', ...headers}, body:JSON.stringify(body)
    })
    const text = await response.text()
    assert.equal(response.status, status, method + ' ' + path + ' returned ' + response.status + ' ' + text.slice(0, 300))
    return text && JSON.parse(text)
  }
  const submit = job => request('runs', 201, job)
  const read = id => request('runs/' + id)
  const wait = (id, status = 'completed') => until(async () => {
    const run = await read(id)
    if (run.status === status) return run
    assert.ok(!run.finishedAt, 'Unexpected terminal state ' + JSON.stringify(run).slice(0, 750))
  }, 15000)
  const stop = id => request('runs/' + id + '/cancel', 204, {})
  return { ...server, request, submit, read, wait, stop }
}

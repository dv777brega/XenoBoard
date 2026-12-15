#!/usr/bin/env node
// Protocol double for isolated tests. No network, credentials or model calls.
import assert from 'node:assert/strict'
import { readFile, writeFile } from 'node:fs/promises'
import { setTimeout as delay } from 'node:timers/promises'

const args = process.argv.slice(2)
const option = key => args.includes(key) ? args[args.indexOf(key) + 1] : undefined
const emit = value => console.log(JSON.stringify(value))
const message = (text, id = 'item_0') =>
  emit({type: 'item.completed', item: {id, type: 'agent_message', text}})

switch (args[0]) {
  case '--version':
    console.log('codex-cli 0.0.0')
    break
  case 'login':
    assert.equal(args[1], 'status')
    console.error('Logged in using ChatGPT')
    break
  case 'exec': {
    assert.ok(args.includes('--json'))
    assert.ok(args.includes('--ephemeral'))
    assert.ok(args.includes('--ignore-user-config'))
    assert.equal(args.at(-1), '-')
    let prompt = ''
    for await (const chunk of process.stdin.setEncoding('utf8')) prompt += chunk
    assert.ok(prompt.trim())
    const planning = args.includes('--output-schema')
    const write = !planning && prompt.includes('TEST_WRITE')
    assert.equal(option('--sandbox'), write ? 'workspace-write' : 'read-only')
    if (prompt.includes('TEST_MODEL')) {
      assert.equal(option('--model'), 'test')
      assert.match(args.join(' '), /model_reasoning_effort.*low/)
    }
    emit({type: 'thread.started', thread_id: 'fixture'})
    emit({type: 'turn.started'})
    if (prompt.includes('WAIT_FOR_CANCEL')) {
      message('Ready ' + process.pid)
      await delay(30000)
    }
    if (prompt.includes('TEST_FAILURE')) {
      console.error('Fixture failure')
      process.exit(2)
    }
    emit({type: 'item.completed', item: {id: 'cmd', type: 'command_execution',
      command: 'echo fixture', aggregated_output: 'fixture output\nTEST_TOKEN=privacyCheck', exit_code: 0, status: 'completed'}})
    emit({type: 'item.completed', item: {id: 'thought', type: 'reasoning', text: 'private reasoning'}})
    if (prompt.includes('TEST_TURN_FAILED')) {
      emit({type: 'turn.failed', error: {message: 'private error'}})
      process.exit(0)
    }
    if (planning) {
      JSON.parse(await readFile(option('--output-schema'), 'utf8'))
      const tasks = ['architect', 'sentinel'].map(agentId => ({
        agentId, prompt: prompt.includes('TEST_WRITE') ? 'TEST_WRITE ' + agentId : 'Review ' + agentId
      }))
      if (prompt.includes('TEST_BAD_PLAN')) tasks[1].agentId = 'xeno'
      if (prompt.includes('TEST_MULTI')) {
        tasks[0].prompt = 'TEST_ARTIFACT'
        tasks[1].prompt = 'TEST_REVIEW'
        tasks[1].dependsOn = ['architect']
      }
      message(JSON.stringify({tasks}))
    } else if (prompt.includes('TEST_CONTEXT')) {
      assert.match(prompt, /saved detail/)
      assert.match(prompt, /targeted detail/)
      assert.doesNotMatch(prompt, /excluded detail/)
      message(['XENO_MESSAGE invalid', ...['first', 'second'].map(text =>
        'XENO_MESSAGE ' + JSON.stringify({to:'user', kind:'question', text}))].join('\n'))
    } else if (prompt.includes('TEST_ARTIFACT')) {
      message('Review artifact: sample.mjs')
    } else if (write) {
      assert.equal(await readFile('README.md', 'utf8'), 'Baseline')
      await writeFile('fixture.txt', 'Edited')
      message('Edited ' + process.cwd())
    } else if (prompt.includes('TEST_STREAM')) {
      message('Partial output')
      await delay(750)
      message('Final output', 'item_1')
    } else if (prompt.includes('TEST_INSTRUCTIONS') && prompt.includes('TEST_PROMPT')) {
      message('Received instructions and prompt')
    } else {
      message('Fixture reply')
    }
    emit({type: 'turn.completed', usage: {input_tokens: 12, cached_input_tokens: 4, output_tokens: 3}})
    break
  }
  default:
    throw new Error('Unexpected command')
}

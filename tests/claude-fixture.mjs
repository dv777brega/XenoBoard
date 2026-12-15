#!/usr/bin/env node
// An isolated stream-json protocol fixture. Never reads native credentials or contacts a service.
import assert from 'node:assert/strict'
import { randomUUID } from 'node:crypto'
import { existsSync } from 'node:fs'
import { appendFile, writeFile } from 'node:fs/promises'
import { join } from 'node:path'
import { setTimeout as delay } from 'node:timers/promises'

const args = process.argv.slice(2)
const option = key => args.includes(key) ? args[args.indexOf(key) + 1] : undefined
const emit = value => console.log(JSON.stringify(value))
const path = name => join(process.env.HOME, name)
if (args.includes('--version')) {
  console.log('2.1.341 (Claude Code)')
} else if (args[0] === 'auth' && args[1] === 'status') {
  const loggedIn = !existsSync(path('signed-out'))
  emit({loggedIn, authMethod: loggedIn ? 'claude.ai' : 'none', email: 'private@example.invalid'})
  if (!loggedIn) process.exitCode = 1
} else {
  assert.ok(args.includes('-p') || args.includes('--print'))
  assert.ok(args.includes('--verbose'))
  assert.ok(args.includes('--include-partial-messages'))
  assert.ok(args.includes('--strict-mcp-config'))
  assert.equal(option('--permission-mode'), 'dontAsk')
  assert.equal(option('--output-format'), 'stream-json')
  assert.ok(!args.includes('--dangerously-skip-permissions'))
  let prompt = ''
  for await (const chunk of process.stdin.setEncoding('utf8')) prompt += chunk
  assert.ok(prompt.trim())
  const tools = option('--tools') || ''
  assert.doesNotMatch(tools, /Bash|Task|Agent|WebFetch/)
  if (prompt.includes('TEST_MCP')) {
    assert.deepEqual(JSON.parse(option('--mcp-config')), {
      mcpServers: {docs: {type: 'http', url: 'http://127.0.0.1:8123/docs'}}
    })
    assert.deepEqual(option('--allowedTools').split(',').filter(t => t.startsWith('mcp__')), ['mcp__docs__lookup'])
  } else {
    assert.equal(option('--disallowedTools'), 'mcp__*')
  }
  if (prompt.includes('TEST_EDIT')) {
    assert.match(tools, /Write/)
    assert.match(tools, /Edit/)
    await writeFile('addition.txt', 'review me\n')
  } else {
    assert.doesNotMatch(tools, /Write|Edit/)
  }
  if (prompt.includes('TEST_PROFILE')) {
    const context = prompt + args.join(' ')
    assert.match(context, /PROFILE_INSTRUCTIONS/)
    assert.match(context, /PROFILE_SKILL/)
    assert.equal(Number(option('--max-budget-usd')), 1.25)
  }
  const resume = option('--resume')
  const session_id = resume ?? randomUUID()
  emit({type:'system', subtype:'init', session_id, tools:tools.split(','), model:option('--model') || 'default'})
  const block = value => emit({type:'assistant', session_id, message:{role:'assistant', content:[value]}})
  const reply = text => block({type:'text',text})
  if (prompt.includes('TEST_LIMIT')) {
    const counter = path('attempts')
    const first = !existsSync(counter)
    await appendFile(counter, Date.now() + '\n')
    if (first) {
      emit({type:'result', subtype:'success', is_error:true, result:'Rate limit exceeded (429)', session_id})
      process.exit(1)
    }
  }
  if (prompt.includes('TEST_WAIT')) {
    reply('Running ' + process.pid)
    await delay(30000)
  }
  if (prompt.includes('TEST_REVIEW')) {
    assert.match(prompt, /Review artifact: sample.mjs/)
    assert.doesNotMatch(prompt, /private reasoning|privacyCheck/)
  }
  let text = resume ? 'Session continued' : 'Completed review'
  if (prompt.includes('TEST_LEAK')) {
    text += ' Bearer privacyCheckShouldNeverEscape'
    console.error('private diagnostic privacyCheckShouldNeverEscape')
  }
  if (prompt.includes('TEST_STREAM')) {
    block({type:'thinking',thinking:'private reasoning'})
    block({type:'tool_use', id:'read1', name:'Read', input:{file_path:'README.md'}})
    emit({type:'user', session_id, message:{role:'user', content:[{
      type:'tool_result',tool_use_id:'read1',content:'Baseline\nTEST_TOKEN=privacyCheck'
    }]}})
    for (const event of [
      {type:'content_block_start', index:0, content_block:{type:'text', text:''}},
      {type:'content_block_delta', index:0, delta:{type:'text_delta', text:'Completed '}},
      {type:'content_block_delta', index:0, delta:{type:'text_delta', text:'review'}},
      {type:'content_block_stop', index:0}
    ]) emit({type:'stream_event', session_id, event})
    await delay(450)
  }
  if (prompt.includes('TEST_BAD_JSON')) {
    console.log('deliberately malformed stream')
    process.exit(0)
  }
  if (args.includes('--json-schema')) {
    const plan = {tasks:[{agentId:'architect',prompt:'Review fixture',dependsOn:[]}]}
    emit({type:'result', subtype:'success', structured_output:plan, is_error:false, session_id, result:''})
  } else {
    reply(text)
    emit({type:'result', subtype:'success', result:text, is_error:false, session_id,
      usage:{input_tokens:11,cache_read_input_tokens:5,cache_creation_input_tokens:2,output_tokens:4}})
  }
}

import test from 'node:test'
import assert from 'node:assert/strict'
import {mkdir,writeFile,symlink} from 'node:fs/promises'
import {join} from 'node:path'
import {setup} from './server.mjs'

const skill = marker=>'---\nname: local-review\ndescription: Test skill\n---\nEXT_MARKER_'+marker

async function board(t,options){
  const server=await setup(t,options)
  const {request,submit,wait}=server
  const inspect=source=>request('extensions/inspect',200,source)
  const install=async (source,expected=null,trustHook=false)=>{
    const item=await inspect(source)
    await request('extensions/install',200,{...source,digest:item.digest,expected,confirm:true,trustHook})
    return item
  }
  const change=(item,action,binding={},status=200)=>request('extensions/'+item.id,status,
    {digest:item.digest,action,confirm:true,...binding})
  const run=async(agentId,project)=> (await wait((await submit({agentId,project,prompt:'TEST_EXTENSIONS'})).id)).output
  return {...server,run,inspect,install,change}
}

test('local skills stay isolated across XENO delegation, restarts, updates and rollback',async t=>{
  const {root,run,request,install,inspect,change,restart,submit,wait,workspace}=await board(t)
  const dir=join(root,'safe plugin')
  const file=join(dir,'SKILL.md')
  await mkdir(dir)
  await writeFile(file,skill('FIRST'))
  const source={source:dir}
  const preview=await inspect(source)
  await request('extensions/install',400,{...source,digest:preview.digest})
  await writeFile(file,skill('OTHER'))
  await request('extensions/install',400,{...source,digest:preview.digest,confirm:true})
  await writeFile(file,skill('FIRST'))
  const first=await install(source)
  const original=await request('agents/architect')
  await change(first,'assign',{agentId:'architect'})
  assert.equal(await run('architect'),'Fixture reply')
  const job={agentId:'architect',prompt:'TEST_WRITE',writable:true}
  const grant=await request('approval',200,job)
  await change(first,'enable')
  await request('runs',400,{...job,...grant})
  await restart()
  assert.deepEqual(await request('agents/architect'),original)
  assert.equal(await run('architect'),'EXT_MARKER_FIRST')
  assert.equal(await run('sentinel'),'Fixture reply')
  const plan=await wait((await submit({agentId:'xeno',prompt:'Delegate'})).id)
  const workers=(await request('dashboard')).runs.filter(r=>r.parentId===plan.id)
  assert.equal(workers.length,2)
  for(const worker of workers){
    assert.equal((await wait(worker.id)).output,worker.agentId==='architect'?'EXT_MARKER_FIRST':'Fixture reply')
  }
  await writeFile(file,skill('SECOND'))
  const second=await install(source,first.digest)
  assert.equal(await run('architect'),'Fixture reply')
  await change(second,'enable')
  assert.equal(await run('architect'),'EXT_MARKER_SECOND')
  await change(second,'rollback')
  await change(first,'enable')
  assert.equal(await run('architect'),'EXT_MARKER_FIRST')
  await change(first,'unassign',{agentId:'architect'})
  await change(first,'assign',{project:workspace})
  assert.equal(await run('sentinel',workspace),'EXT_MARKER_FIRST')
  assert.equal(await run('sentinel',join(workspace,'src')),'Fixture reply')
  await change(first,'assign')
  assert.equal(await run('sentinel',join(workspace,'src')),'EXT_MARKER_FIRST')
  await change(first,'disable')
  assert.equal(await run('architect'),'Fixture reply')
  await change(first,'remove')
  assert.deepEqual((await request('extensions')).installed,[])
})

test('untrusted sources, symlinks, uploaded skills, external discovery and hooks',async t=>{
  const {root,request,inspect,change,run,install}=await board(t)
  const folder=join(root,'.agents/skills/example')
  await mkdir(folder,{recursive:true})
  await writeFile(join(folder,'SKILL.md'),skill('OUTSIDE'))
  assert.ok((await request('extensions')).external.some(e=>e.source===folder))
  assert.equal(await run('architect'),'Fixture reply')
  const dir=join(root,'import')
  await mkdir(dir)
  await symlink(join(folder,'SKILL.md'),join(dir,'SKILL.md'))
  for(const source of ['https://github.com.evil.org/user/repo','https://github.com/user/repo;whoami','file:///etc',dir]){
    await request('extensions/inspect',400,{source})
  }
  await request('extensions/inspect',400,{source:folder,path:'../example'})
  const item=await install({source:'upload:SKILL.md',skill:skill('UPLOADED')})
  await change(item,'assign',{agentId:'nexus'})
  await change(item,'enable')
  assert.equal(await run('nexus'),'EXT_MARKER_UPLOADED')
  const hooks=join(root,'hooks')
  await mkdir(hooks)
  await writeFile(join(hooks,'xenoboard.json'),JSON.stringify({name:'safe-hook',beforeTask:'console.log("EXT_MARKER_HOOK")'}))
  const preview=await inspect({source:hooks})
  await request('extensions/install',400,{source:hooks,digest:preview.digest,confirm:true})
  if((await request('extensions')).hooks){
    const hook=await install({source:hooks},null,true)
    await change(hook,'assign',{agentId:'architect'})
    await change(hook,'enable',{confirm:false},400)
    await change(hook,'enable')
    assert.equal(await run('architect'),'EXT_MARKER_HOOK')
    assert.equal(await run('sentinel'),'Fixture reply')
  }
})

test('MCP extensions require an approved endpoint and a compatible individual agent',async t=>{
  const server={name:'docs',url:'http://127.0.0.1:8123/docs',tools:['lookup']}
  const {request,install,change,submit,wait}=await board(t,{claude:true,mcp:[server]})
  await request('extensions/inspect',400,{source:'mcp:unknown'})
  const mcp=await install({source:'mcp:docs'})
  await change(mcp,'assign',{},400)
  await change(mcp,'assign',{agentId:'architect'},400)
  const agent=await request('agents',201,{provider:'claude',name:'Test',role:'Review',color:'#abcdef',instructions:'Review'})
  await change(mcp,'assign',{agentId:agent.id})
  await change(mcp,'enable')
  await wait((await submit({agentId:agent.id,prompt:'TEST_MCP'})).id)
  await change(mcp,'disable')
  await wait((await submit({agentId:agent.id,prompt:'No grant'})).id)
  await change(mcp,'enable')
  const catalog=await request('mcp')
  assert.deepEqual(catalog.extensions,[{agentId:agent.id,name:'docs',valid:true}])
  await request('mcp/grants',200,{agentId:agent.id,names:[],digest:catalog.digest,confirm:true})
  assert.deepEqual((await request('mcp')).extensions,[])
  await wait((await submit({agentId:agent.id,prompt:'Revoked'})).id)
})

test('Claude installation checks its native cache, strips hooks and isolates same-provider sessions', async t=>{
  const {root,request,install,change,submit,wait,restart}=await board(t,{claude:true})
  const dir=join(root,'plugin')
  await mkdir(join(dir,'.claude-plugin'),{recursive:true})
  await writeFile(join(dir,'SKILL.md'),skill('NATIVE'))
  const file=join(dir,'.claude-plugin/plugin.json')
  for(const manifest of ['{"name":"foo","name":"bar"}','{"name":"foo","config":{"apiKey":"private"}}','{"name":"../escape"}']){
    await writeFile(file,manifest)
    await request('extensions/inspect',400,{source:dir,provider:'claude'})
  }
  await writeFile(file,JSON.stringify({name:'example',hooks:{command:'excluded'}}))
  const item=await install({source:dir,provider:'claude'})
  assert.match(item.package.permissions.join(' '),/hooks excluded/)
  const profile=name=>request('agents',201,{provider:'claude',model:'sonnet',effort:'medium',name,role:'Review',color:'#abcdef',instructions:'Review'})
  const a=await profile('First'),b=await profile('Second')
  await change(item,'assign',{agentId:'architect'},400)
  await change(item,'assign',{agentId:a.id})
  await change(item,'enable')
  await restart()
  const run=async(agent,prompt)=>wait((await submit({agentId:agent.id,prompt:prompt+' TEST_SONNET'})).id)
  await Promise.all([run(a,'TEST_PLUGIN'),run(b,'No plugin')])
  await change(item,'remove')
  await run(a,'No plugin')
})

test('agent templates never grant permissions or replace assigned skills on update',async t=>{
  const {root,request,install,change,inspect}=await board(t)
  const source=join(root,'example')
  await mkdir(source)
  await writeFile(join(source,'SKILL.md'),skill('SAFE'))
  const first=await install({source})
  await change(first,'assign')
  const role={name:'Custom',role:'Reviewer',instructions:'Check results',provider:'codex',model:'test',effort:'low'}
  await writeFile(join(source,'agent.json'),JSON.stringify(role))
  const item=await inspect({source})
  assert.equal(item.package.roles[0].defaultPermission,'read-only')
  await request('extensions/install',400,{source,digest:item.digest,expected:first.digest,confirm:true})
  const team=await install({source:'upload:team.json',skill:JSON.stringify({name:'Review',roles:[role]})})
  await change(team,'enable')
  await change(team,'assign',{},400)
  assert.ok(!(await request('dashboard')).agents.some(a=>a.name===role.name))
})

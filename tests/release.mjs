// Smoke-test both packaged launchers with disposable data and no provider calls.
import assert from 'node:assert/strict'
import {spawn, execFileSync} from 'node:child_process'
import {chmodSync,copyFileSync,existsSync, mkdtempSync, mkdirSync, readFileSync, rmSync} from 'node:fs'
import {tmpdir} from 'node:os'
import {join,resolve} from 'node:path'
import {setTimeout as delay} from 'node:timers/promises'
import {once} from 'node:events'
import {createHash} from 'node:crypto'
import {chromium} from 'playwright'

const win=process.platform==='win32'
const out=resolve('dist/v0.1.0-beta.1')
const root=mkdtempSync(join(tmpdir(),'xb release '))
const project=join(root,'test project')
mkdirSync(project)
const data=join(root,'data')
const fixture=join(root,win?'fixture.exe':'fixture')
copyFileSync(process.execPath,fixture)
if(!win)chmodSync(fixture,0o700)
const port=process.env.XENO_TEST_PORT||'15881'
const url='http://localhost:'+port
const env={...process.env,XENO_PORT:port,XENO_DATA_DIR:data,XENO_WORKSPACE:project,XENO_OLLAMA_PORT:'1',
  XENO_CODEX:fixture,XENO_CLAUDE:join(root,'absent'),XENO_GEMINI:join(root,'absent'),
  XENO_KIMI:join(root,'absent'),XENO_COPILOT:join(root,'absent'),XDG_DATA_HOME:join(root,'xdg'),
  APPIMAGE_EXTRACT_AND_RUN:'1'}
if(!win)Object.assign(env,{HOME:root,DBUS_SESSION_BUS_ADDRESS:''})
const run=(exe,args)=>execFileSync(exe,args,{cwd:root,env,stdio:'inherit',timeout:120000})
const get=async path=>{
  const response=await fetch(url+'/api/'+path)
  assert.equal(response.status,200)
  return response.json()
}
const post=(path,body)=>fetch(url+'/api/'+path,{method:'POST',headers:{'content-type':'application/json'},body:JSON.stringify(body)})
async function waitFor(check){
  for(let i=0;i<200;i++){
    if(await check())return
    await delay(150)
  }
  throw Error('Timed out: '+check)
}
async function launch(exe,first){
  console.log('Checking',exe)
  const child=spawn(exe,['--no-browser'],{cwd:root,stdio:'inherit',env})
  const exited=once(child,'exit')
  try{
    await waitFor(async()=>{
      assert.equal(child.exitCode,null)
      return fetch(url+'/api/desktop').then(r=>r.ok,()=>false)
    })
    const system=await get('system')
    assert.ok(system.desktop && system.windows===win)
    assert.ok(existsSync(join(data,'xenoboard.db')))
    assert.equal((await fetch(url+'/api/system',{headers:{Origin:'https://example.org'}})).status,403)
    assert.equal((await post('providers/codex/install',{command:'untrusted',confirm:true})).status,400)
    assert.equal((await post('desktop/quit',{confirm:false})).status,400)
    const providers=await get('providers')
    assert.ok(providers.find(p=>p.id==='codex').installed)
    if(win){
      assert.ok(providers.filter(p=>p.preview).every(p=>!p.available))
      assert.equal((await post('approval',{agentId:'architect',project:project.slice(0,3),prompt:'test',writable:true})).status,400)
      if(process.env.GITHUB_ACTIONS && first){
        assert.equal(providers.find(p=>p.id==='claude').hasKey,false)
        try{
          const r=await post('providers/claude/connect',{key:'disposable-test-key'})
          assert.ok(r.ok && (await r.json()).hasKey)
        }finally{
          const res=await fetch(url+'/api/providers/claude/key',{method:'DELETE'})
          assert.ok(res.ok)
        }
      }
    }
    if(first){
      const browser=await chromium.launch()
      try{
        const page=await browser.newPage()
        assert.equal((await page.goto(url)).status(),200)
        await page.getByText('Welcome to XenoBoard',{exact:true}).waitFor()
        await page.getByRole('button',{name:'Set up Codex'}).click()
        await page.getByText('Verify the connection',{exact:false}).waitFor()
        await page.reload()
        await page.getByRole('button',{name:'Quit XenoBoard'}).waitFor()
        assert.equal(await page.getByRole('dialog').count(),0)
      }finally{await browser.close()}
      const r=await post('agents',{name:'Upgrade test',role:'QA',instructions:'Read',provider:'codex',color:'#abcdef'})
      assert.equal(r.status,201)
      run(exe,['--no-browser'])
    }else assert.ok((await get('dashboard')).agents.some(a=>a.name==='Upgrade test'))
    run(exe,['--no-browser','--stop'])
    assert.equal((await exited)[0],0)
  }finally{
    if(child.exitCode===null)child.kill()
  }
}
try{
  for(const line of readFileSync(join(out,'SHA256SUMS-'+(win?'win':'linux')+'-x64.txt'),'utf8').trim().split('\n')){
    const [sha,name]=line.split('  ')
    assert.equal(createHash('sha256').update(readFileSync(join(out,name))).digest('hex'),sha)
  }
  if(win){
    run('tar',['-xf',join(out,'XenoBoard-Portable-win-x64.zip')])
    await launch(join(root,'XenoBoard.exe'),true)
    const dir=mkdtempSync(join(tmpdir(),'xb-installed-'))
    run(join(out,'XenoBoard-Setup-x64.exe'),['/S','/D='+dir])
    const link=join(env.APPDATA,'Microsoft','Windows','Start Menu','Programs','XenoBoard.lnk')
    assert.ok(existsSync(link))
    await launch(join(dir,'XenoBoard.exe'),false)
    run(join(dir,'Uninstall.exe'),['/S'])
    await waitFor(()=>!existsSync(join(dir,'XenoBoard.exe'))&&!existsSync(link))
    assert.ok(existsSync(join(data,'xenoboard.db')))
  }else{
    run('tar',['-xzf',join(out,'XenoBoard-linux-x64.tar.gz')])
    const exe=join(root,'XenoBoard','XenoBoard')
    run(exe,['--integrate'])
    const menu=join(env.XDG_DATA_HOME,'applications/io.github.dv777brega.XenoBoard.desktop')
    assert.ok(readFileSync(menu,'utf8').includes(exe))
    run(exe,['--remove-menu'])
    assert.ok(!existsSync(menu))
    await launch(exe,true)
    await launch(join(out,'XenoBoard-x86_64.AppImage'),false)
  }
  console.log('Package tests passed')
}finally{rmSync(root,{recursive:true,force:true,maxRetries:5})}

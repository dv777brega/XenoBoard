import { ChangeDetectionStrategy, ChangeDetectorRef, Component, Input, inject } from '@angular/core';
import type { App } from './main';
import { emptyAgent, Agent } from './models';
import { ProjectDirectory } from './directory';
import { SymbolIcon } from './icons';

type Source = {source:string; path:string; provider:string; skill?:string};
type Role = Pick<Agent,'name'|'role'|'instructions'> & Partial<Agent>;
type Package = Source & {
  name:string; version:string; kind:string; instructions:string; permissions:string[]; marketplace?:string; revision?:string;
  dependencies:string[]; manifest:string; commands:string; hook?:string; mcp?:string; roles?:Role[]; recommendations?:string;
};
type Preview = {id:string; digest:string; package:Package};
type Binding = {agentId:string; project:string};
type Installed = Preview & {enabled:boolean; bindings:Binding[]; previous?:string};
type Runtime = {id:string; name:string; version:string; native:boolean; available:boolean};
type Entry = {name:string; source:string; path:string; kind:string; description:string; endpoint?:string; marketplace?:string; unsupported?:boolean};
type Inventory = {installed:Installed[]; external:(Source & {name:string})[]; servers:{name:string}[]; hooks:boolean};

const catalog:Entry[] = [
  ['Ponytail','DietrichGebert/ponytail','Plugin','Minimal changes, code review and audits. Provider hooks excluded.'],
  ['Superpowers','obra/superpowers','Plugin','Planning, test-driven development and debugging skills.'],
  ['Frontend design','anthropics/skills','Skill','Interface design and implementation guidance.','skills/frontend-design'],
  ['Context7','upstash/context7','MCP','Library documentation and examples.','','context7'],
  ['Playwright MCP','microsoft/playwright-mcp','MCP','Browser automation through Playwright.','','playwright'],
  ['GitHub MCP','github/github-mcp-server','MCP','Repository, issue and pull request tools.','','github'],
  ['Roblox Studio MCP','Roblox/roblox-studio-agent-plugin','MCP','Requires Studio and a trusted bridge to its built-in server.','','roblox'],
  ['Blender MCP','ahujasid/mcp-for-blender','MCP','Community integration requiring Blender and its add-on.','','blender'],
].map(([name,repo,kind,description,path,endpoint]) =>
  ({name,source:'https://github.com/'+repo,kind,description,path:path||'',endpoint}));

const teams = [
  ['Full-stack web development','Frontend design, Context7, Playwright MCP','UI engineer','API engineer','Browser tester'],
  ['C++ desktop software','Superpowers, GitHub MCP','C++ architect','Desktop UI developer','Performance tester'],
  ['Unity game development','Context7, Blender MCP','Gameplay programmer','Technical artist','Playtest engineer'],
  ['Roblox development','Roblox Studio MCP, Blender MCP','Luau developer','World designer','Multiplayer tester'],
  ['Python and AI development','Context7, Superpowers','Data engineer','ML developer','Evaluation engineer'],
  ['Embedded systems and ESP32','Context7, GitHub MCP','Firmware developer','Hardware integrator','Device tester'],
  ['Linux software development','Ponytail, Superpowers','Systems developer','Packaging engineer','Security reviewer'],
].map(([name,recommendations,...roles]) => ({
  name,recommendations, roles:roles.map(role=>({name:role,role,
    instructions:'Work as the '+role+' on '+name+'. Coordinate interfaces with the team and report verification results.'}))
}));

@Component({selector:'x-extensions',changeDetection:ChangeDetectionStrategy.Eager,
  imports:[ProjectDirectory,SymbolIcon], templateUrl:'./extensions.html',styleUrl:'./extensions.css'})
export class Extensions {
  @Input({required:true}) app!:App;
  cd=inject(ChangeDetectorRef);
  inventory:Inventory={installed:[],external:[],servers:[],hooks:false};
  runtimes:Runtime[]=[];
  entries=catalog;
  teams=teams;
  team?:{name:string; recommendations:string; roles:Role[]};
  tab='Marketplace';
  query='';
  market='';
  busy=false;
  error='';
  notice='';
  folder=false;
  custom=false;
  trust=false;
  input='';
  subpath='';
  provider='portable';
  selected?:Installed;
  preview?:Preview;
  request?:Source;
  updates=new Map<string,Preview>();
  scope='agent';
  agentId='';
  pending='';
  project='';
  async ngOnInit(){
    this.project=this.app.project;
    this.agentId=this.app.agents[0]?.id || '';
    await this.run(async()=>{
      await this.reload();
      this.runtimes=await this.app.request('extensions/runtimes');
    });
  }
  ngDoCheck(){
    if(this.project!==this.app.project && !this.busy){
      this.project=this.app.project;
      this.selected=undefined;
      void this.run(()=>this.reload());
    }
  }
  async run(work:()=>Promise<void>){
    if(this.busy)return;
    this.error=this.notice='';
    this.busy=true;
    try {await work();}
    catch(e){this.error=(e as Error).message;}
    finally{this.busy=false;this.cd.markForCheck();}
  }
  async reload(){
    this.inventory=await this.app.request('extensions?project='+encodeURIComponent(this.app.project));
    this.selected=this.inventory.installed.find(e=>e.id===this.selected?.id);
  }
  switchTab(tab:string){
    this.tab=tab;
    this.query=this.error=this.notice=this.pending='';
    this.preview=this.selected=undefined; this.team=undefined;
    this.custom=this.folder=false;
  }
  match(...parts:string[]){
    return parts.join(' ').toLowerCase().includes(this.query.trim().toLowerCase());
  }
  get visible(){
    return this.inventory.installed.filter(e=>this.match(e.package.name,e.package.kind,e.package.provider)
      && (this.tab!=='Updates'||this.updates.has(e.id)));
  }
  get results(){
    return this.entries.filter(e=>this.match(e.name,e.kind,e.description,e.source));
  }
  get native(){return this.runtimes.filter(r=>r.native)}
  installed(e:Entry){
    return this.inventory.installed.find(i=>(e.marketplace?i.package.marketplace===e.marketplace:
      i.package.source===(e.endpoint?'mcp:'+e.endpoint:e.source)&&i.package.path===e.path)
      && (e.endpoint || i.package.provider===this.provider));
  }
  trusted(name:string){return this.inventory.servers.some(s=>s.name===name)}
  changeMarket(id:string){
    this.run(async()=>{
      const entries:Entry[]=id ? await this.app.request('extensions/marketplace/'+id) : catalog;
      this.market=id;
      this.entries=id?entries.map(e=>({...e,kind:'Plugin',description:e.path})):entries;
    });
  }
  inspect(entry:Entry){
    if(entry.marketplace)return this.review({source:entry.marketplace,path:'',provider:this.provider});
    this.review({source:entry.endpoint?'mcp:'+entry.endpoint:entry.source,path:entry.path,
      provider:entry.endpoint?'portable':this.provider});
  }
  local(){
    this.review({source:this.input.trim().replace(/\/$/,'').replace(/\.git$/,''),path:this.subpath.trim(),provider:this.provider});
  }
  upload(input:HTMLInputElement){
    const file=input.files?.[0];
    input.value='';
    if(!file)return;
    this.run(async()=>{
      if(file.name!=='SKILL.md'||file.size>60000)throw Error('Choose a SKILL.md file up to 60 KB.');
      await this.inspectSource({source:'upload:SKILL.md',path:'',provider:this.provider,skill:await file.text()});
    });
  }
  review(source:Source){
    this.run(()=>this.inspectSource(source));
  }
  async inspectSource(source:Source){
    this.preview=undefined;
    this.trust=false;
    this.request=source;
    this.preview=await this.app.request('extensions/inspect',source);
    this.selected=undefined;
    window.scrollTo(0,0);
  }
  get existing(){return this.inventory.installed.find(i=>i.id===this.preview?.id)}
  install(){
    this.run(async()=>{
      const id=this.preview!.id;
      await this.app.request('extensions/install',{...this.request,confirm:true,digest:this.preview!.digest,
        expected:this.existing?.digest,trustHook:this.trust});
      this.updates.delete(id);
      await this.reload();
      this.switchTab('Installed');
      const item=this.inventory.installed.find(i=>i.id===id);
      if(item)this.select(item);
      this.notice='Installed and disabled. Review assignments before enabling.';
    });
  }
  source(item:Installed):Source {
    const {source,path,provider,marketplace}=item.package;
    return marketplace?{source:marketplace,path:'',provider}:{source,path,provider};
  }
  check(){
    this.run(async()=>{
      this.updates.clear();
      const issues=[];
      for(const item of this.inventory.installed){
        if(item.package.source.startsWith('upload:'))continue;
        try{
          const next:Preview=await this.app.request('extensions/inspect',this.source(item));
          if(next.id===item.id && next.digest!==item.digest)this.updates.set(item.id,next);
        }catch(e){issues.push(item.package.name+' · '+(e as Error).message)}
      }
      this.switchTab('Updates');
      this.error=issues.join(' ');
      this.notice=this.updates.size+' changed sources. Reimport uploaded files to update them.';
    });
  }
  select(item:Installed){
    this.selected=item;
    this.pending='';
    this.scope='agent';
    this.agentId=this.app.agents.find(a=>this.compatible(a,item.package))?.id || '';
  }
  compatible(agent:Agent,p:Package){
    return agent.id!=='xeno'&&(p.provider==='portable'||agent.provider===p.provider)&&(p.kind!=='MCP'||agent.tools!=='files');
  }
  get binding():Binding{
    return {agentId:this.scope==='agent'?this.agentId:'',project:this.scope==='project'?this.app.project:''};
  }
  change(item:Installed,action:string,binding?:Binding){
    this.run(async()=>{
      await this.app.request('extensions/'+item.id,{action,digest:item.digest,confirm:true,...binding});
      this.pending='';
      if(action==='remove'||action==='rollback')this.updates.delete(item.id);
      await this.reload();
      this.notice=action==='rollback'?'Previous version restored and disabled.':'Extension settings saved.';
    });
  }
  editTeam(name:string,recommendations:string,roles:Role[]){
    this.switchTab('Teams');
    this.team={name,recommendations,roles:structuredClone(roles)};
    window.scrollTo(0,0);
  }
  reviewTeam(){
    this.review({source:'upload:team.json',path:'',provider:'portable',skill:JSON.stringify(this.team,null,2)});
  }
  profile(r:Role){
    if(!this.app.provider(r.provider||'codex')){this.error='This profile requires an unsupported provider.';return}
    this.app.show('New agent');
    this.app.draft={...emptyAgent(),name:r.name,role:r.role,instructions:r.instructions,provider:r.provider||'codex',
      model:r.model||'',effort:r.effort||'',access:r.access||'ask',defaultPermission:r.defaultPermission||'read-only'};
    this.app.note='Review this role, runtime and permissions before creating the profile.';
  }
}

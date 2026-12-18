import { ChangeDetectionStrategy } from '@angular/core';
import {Component,Input,inject,ChangeDetectorRef,ViewChild,ElementRef} from '@angular/core';
import {DatePipe} from '@angular/common';
import type {App} from './main';
import {Agent,coordinator, outcomeLabel, Permission, permissionLabel, workspaceWriteDefault} from './models';
import {SymbolIcon} from './icons';
import {ReviewPage} from './review-page';

export type Card={id:string;title:string;prompt:string;agentId:string;priority:string;dependencies:string;status:string;runId:string;writable:boolean;isolate:boolean;updatedAt:string;effectivePermission?:Permission;outcome?:string;permissionWarning?:string};
type Entry={id:string;category:string;title:string;text:string;runId:string;source:string;updatedAt:string};
export type Note={id:string;from:string;to:string;kind:string;text:string;runId:string;createdAt:string};
type Limits={depth:number;executions:number;messages:number};
type Snapshot={tasks:Card[];memory:Entry[];messages:Note[];limits:Limits;history:{taskId:string;status:string;at:string;runId:string}[]};
const empty=():Snapshot=>({tasks:[],memory:[],messages:[],history:[],limits:{depth:1,executions:5,messages:32}});
const card=():Card=>({id:'',title:'',prompt:'',agentId:'',priority:'normal',dependencies:'',status:'backlog',runId:'',writable:false,isolate:false,updatedAt:''});
const entry=():Entry=>({id:'',category:'Architecture',title:'',text:'',runId:'',source:'user',updatedAt:''});
@Component({changeDetection:ChangeDetectionStrategy.Eager,selector:'x-hub',imports:[DatePipe,SymbolIcon,ReviewPage],templateUrl:'./hub.html',styleUrl:'./hub.css'})
export class Hub{
 @Input({required:true}) app!:App;
 @ViewChild('editor') editor!:ElementRef<HTMLDialogElement>;
 cd=inject(ChangeDetectorRef);
 store=empty();project='';rev=-1;seq=0;busy=false;error='';modal='';query='';filter='';view='Board';drag='';remove=false;
 draft=card();memo=entry();guards=empty().limits;
 permissionChoice:boolean|null=null;
 kind='question';to='';text='';link='';
 priorities=['urgent','high','normal','low'];
 categories=['Architecture','Coding standards','Technical decision','Known bug','Completed task','File reference','User instructions','Agent summary'];
 kinds=['question','answer','handoff','assignment','review','artifact','progress','completion'];
 lanes=[
 {name:'Backlog',color:'#9aa9c1',states:['backlog']},
 {name:'Ready',color:'#aa94fa',states:['awaiting approval','queued']},
 {name:'In progress',color:'#5ebaff',states:['planning','running']},
 {name:'Review',color:'#e5b461',states:['reviewing']},
 {name:'Done',color:'#5de6d1',states:['completed','cancelled','failed']}];
 get agents(){return [coordinator,...this.app.agents]}
 get runs(){return this.app.data.runs.filter(r=>r.project===this.project)}
 get wantsWrite(){return this.permissionChoice ?? workspaceWriteDefault(this.app.agent(this.draft.agentId))}
 get writeRestriction(){
  const agent=this.app.agent(this.draft.agentId);
  return this.draft.agentId?this.app.permissionRestriction(agent):'';
 }
 outcomeLabel=outcomeLabel;
 effectivePermission(t:Card){
  const run=this.run(t.runId);
  return run?this.app.runPermission(run):t.effectivePermission?permissionLabel(t.effectivePermission):'';
 }
 agentName(id:string){return id==='user'?'You':id?this.app.agent(id)?.name||'Archived agent':'Unassigned'}
 match(...parts:string[]){return parts.join(' ').toLowerCase().includes(this.query.trim().toLowerCase())}
 get cards(){return this.store.tasks.filter(t=>(!this.filter||this.app.agent(t.agentId)?.provider===this.filter)&&this.match(t.title,t.prompt,this.agentName(t.agentId),t.priority,t.status)).sort((a,b)=>this.priorities.indexOf(a.priority)-this.priorities.indexOf(b.priority))}
 get entries(){return this.store.memory.filter(e=>(!this.filter||e.category===this.filter)&&this.match(e.title,e.text,e.category))}
 get messages(){return this.store.messages.filter(m=>(!this.filter||m.kind===this.filter)&&this.match(m.text,m.kind,this.agentName(m.from),this.agentName(m.to)))}
 get transitions(){return this.store.history.filter(h=>h.taskId===this.draft.id)}
 get levels(){
  const rows:Card[][]=[];let todo=this.cards;const placed=new Set<string>();
  const ids=new Set(todo.map(t=>t.id));
  while(todo.length){
    const row=todo.filter(t=>this.parents(t).every(p=>!ids.has(p.id)||placed.has(p.id)));
    if(!row.length)break;
    rows.push(row);row.forEach(t=>placed.add(t.id));todo=todo.filter(t=>!placed.has(t.id));
  }return rows;
 }
 parents(t:Card){return t.dependencies.split(',').map(id=>this.store.tasks.find(x=>x.id===id)).filter((x):x is Card=>!!x)}
 blocked(t:Card){return this.parents(t).some(d=>d.status!=='completed'||!d.runId)}
 active(t:Card){return ['queued','planning','running'].includes(t.status)}
 run(id:string){return this.app.data.runs.find(r=>r.id===id)}
 lane(states:string[]){return this.cards.filter(t=>states.includes(t.status))}
 lastTab='';
 ngDoCheck(){
   if(this.lastTab!==this.app.tab){this.lastTab=this.app.tab;this.filter=this.query=this.error=''}
   if(!this.app.project)return;
   if(this.project!==this.app.project){
     this.project=this.app.project;this.store=empty();this.rev=-1;this.link=this.text=this.to='';this.close()
   }
   if(this.rev!==this.app.revision){this.rev=this.app.revision;void this.load()}
 }
 async load(){
   const seq=++this.seq;
   try{const data=await this.app.request('hub?project='+encodeURIComponent(this.project));if(seq===this.seq)this.store=data}
   catch(e){if(seq===this.seq)this.error=(e as Error).message}
   finally{this.cd.markForCheck()}
 }
 async act(path:string,body:unknown,method='POST'){
   if(this.busy)return false;
   this.busy=true;this.error='';
   try{await this.app.request(path,body,method);await this.app.refresh();await this.load();return true}
   catch(e){this.error=(e as Error).message;return false}
   finally{this.busy=false;this.cd.markForCheck()}
 }
 show(mode:string){this.error='';this.modal=mode;this.remove=false;this.editor.nativeElement.showModal()}
 close(){this.editor?.nativeElement.close();this.modal='';this.error=''}
 edit(t?:Card,agentId=''){
  this.draft=t?{...t}:{...card(),agentId};
  this.permissionChoice=t?t.writable:null;
  this.show('task')
 }
 remember(e?:Entry){this.memo=e?{...e}:entry();this.show('entry')}
 limit(){this.guards={...this.store.limits};this.show('limits')}
 toggle(id:string){
  const ids=new Set(this.draft.dependencies.split(',').filter(Boolean));
  if(!ids.delete(id))ids.add(id);
  this.draft.dependencies=[...ids].join(',')
 }
 async save(){
   let ok=false;
   if(this.modal==='task'&&(!this.wantsWrite||!this.writeRestriction)){
    ok=await this.saveCard({...this.draft,writable:this.wantsWrite});
   }
   if(this.modal==='entry')ok=await this.act('memory'+(this.memo.id?'/'+this.memo.id:''),{...this.memo,project:this.project},this.memo.id?'PUT':'POST');
   if(this.modal==='limits')ok=await this.act('hub/limits',{project:this.project,...this.guards},'PUT');
   if(ok)this.close();this.cd.markForCheck()
 }
 saveCard(t:Card){return this.act('tasks'+(t.id?'/'+t.id:''),{...t,project:this.project},t.id?'PUT':'POST')}
 async deleteEntry(){if(!this.remove){this.remove=true;return}if(await this.act('memory/'+this.memo.id,undefined,'DELETE'))this.close()}
 stage(t:Card,status:string){return this.act('tasks/'+t.id+'/stage',{status})}
 cancel(t:Card){return this.active(t)?this.act('runs/'+t.runId+'/cancel',{}):this.stage(t,'cancelled')}
 async cancelDraft(){if(await this.cancel(this.draft))this.close();this.cd.markForCheck()}
 drop(a:Agent){
   const t=this.store.tasks.find(t=>t.id===this.drag);this.drag='';
   if(!t||this.active(t)||a.id===t.agentId)return;
   const restriction=this.app.permissionRestriction(a);
   if(t.writable&&restriction){this.error='Workspace-write unavailable. '+restriction;return}
   void this.saveCard({...t,agentId:a.id})
 }
 async launch(t:Card){
   const a=this.app.agent(t.agentId);
   if(!a||this.blocked(t)||this.busy)return;
   const restriction=this.app.permissionRestriction(a);
   if(t.writable&&restriction){this.error='Workspace-write unavailable. '+restriction;return}
   if(t.writable&&t.status!=='awaiting approval'&&!await this.stage(t,'awaiting approval'))return;
   this.app.approveRun({taskId:t.id,agentId:a.id,project:this.project,prompt:t.prompt,
    model:a.model,effort:a.effort,provider:a.id==='xeno'?this.app.planner:a.provider,
    writable:t.writable,isolate:t.isolate,dependsOn:this.parents(t).map(p=>p.runId).join(','),sessionId:''});
   this.cd.markForCheck()
 }
 async post(){
   if(await this.act('messages',{project:this.project,to:this.to,kind:this.kind,text:this.text,runId:this.link})){
     this.text=this.link='';this.cd.markForCheck()
   }
 }
 summary(id:string){
   const r=this.run(id);
   this.memo.runId=id;
   if(r){this.memo.category='Agent summary';this.memo.title=r.prompt.slice(0,120);this.memo.text=r.output.slice(0,8000)}
 }
 openRun(id:string){const run=this.run(id);if(run){this.close();this.app.openSession(run)}}
}

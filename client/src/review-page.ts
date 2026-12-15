import {Component,Input,Output,EventEmitter,ChangeDetectorRef,inject} from '@angular/core';
import {DatePipe} from '@angular/common';
import {SymbolIcon} from './icons';
import {Transcript} from './transcript';
import type {App} from './main';
import type {Note} from './hub';
import type {Review} from './models';

@Component({selector:'x-review-page',imports:[Transcript,SymbolIcon,DatePipe],styleUrl:'./hub.css',template: `
<div class="tools">
 <select aria-label="Review source" class="source" [value]="id" (change)="id=$any($event.target).value;load()">
  <option value="">Project checkout</option>
  @for(r of worktrees;track r.id){
   <option [value]="r.id">{{app.agent(r.agentId)?.name}} · {{r.prompt.slice(0,80)}}</option>
  }
 </select>
 <button (click)="load()" class="secondary"><x-icon name="RefreshCw"/>Refresh</button>
 <div class="spacer"></div>
 @if(id&&run){
  <button class="secondary" (click)="app.openSession(run)">Open session</button>
  @if(patch&&!patch.conflict){
   <button class="primary" (click)="confirm=true">Review merge</button>
  }
 }
</div>
@if(error){<p role="alert" class="warn">{{error}}</p>}
@if(status){<p class="tag">{{status}}</p>}
@if(confirm){
 <div class="approval"><p>Apply all reviewed changes, including any deletions, to {{project}}? This changes files without committing.</p>
 <button class="secondary" (click)="confirm=false">Decline</button><button class="primary" [disabled]="busy" (click)="merge()">Approve and apply</button></div>
}
<div class="review">
 <section class="files">
  <h2><x-icon name="FileDiff"/>Changed files <small>{{files.length}}</small></h2>
  @if(id){<small class="path">{{run?.worktree}}</small>}
  <button class="file" [class.chosen]="!file" (click)="select('')">All changes</button>
  @for(f of files;track $index){<button class="file" [class.chosen]="f===file" (click)="select(f)">{{f}}</button>}
  <h2><x-icon name="GitBranch"/>Checkpoints</h2>
  @for(c of checkpoints;track c){<p class="checkpoint"><code>{{c.slice(0,c.indexOf('\\t'))}}</code> {{c.slice(c.indexOf('\\t')+1)}}</p>}
  @empty{<small>No commits available</small>}
 </section>
 <section class="changes">
  <div class="segment">
   @for(v of ['Diff','Test output','Comments'];track v){
    <button [class.on]="mode===v" (click)="mode=v">{{v}}</button>
   }
  </div>
  @if(patch?.reason){<p class="warn">{{patch?.reason}}</p>}
  @if(mode==='Comments'){
   <div class="comments">
    @for(m of comments;track m.id){<article><small>{{m.from==='user'?'You':app.agent(m.from)?.name}} · {{m.createdAt|date:'medium'}}</small><p>{{m.text}}</p></article>}
    @empty{<p class="hint">Leave a review comment for this checkout or worktree.</p>}
   </div>
   <textarea aria-label="Review comment" placeholder="Add a review comment…" [value]="text" (input)="text=$any($event.target).value" maxlength="4000"></textarea>
   <button class="primary" [disabled]="busy||!text.trim()" (click)="comment()">Post comment</button>
  }@else if(mode==='Test output'){
   @if(!id){
    <select aria-label="Command session" [value]="commandId" (change)="commandId=$any($event.target).value">
     <option value="">Choose a run with command output</option>
     @for(r of logs;track r.id){<option [value]="r.id">{{r.prompt.slice(0,100)}}</option>}
    </select>
   }
   <small>Recorded commands and exit codes. Run completion alone does not indicate test success.</small>
   @if(output){<x-transcript mode="Terminal" [text]="output"/>}@else{<p class="hint">No command output selected or recorded.</p>}
  }@else if(loading){<p class="hint">Reading changes…</p>}
  @else if(visible){<x-transcript mode="Diff" [initialFollow]="false" [text]="visible"/>}
  @else{<div class="emptybox"><x-icon name="FileDiff"/><h2>{{files.length?'No tracked diff for this selection':'No diff available'}}</h2><p>Untracked files are listed by name. Choose a completed worktree to review and apply its patch.</p></div>}
 </section>
</div>
`})
export class ReviewPage{
 @Input({required:true}) app!:App;
 @Input() project='';
 @Input() messages:Note[]=[];
 @Output() changed=new EventEmitter<void>();
 cd=inject(ChangeDetectorRef);
 id='';commandId='';diff='';file='';error='';text='';mode='Diff';seq=0;busy=false;confirm=false;loading=false;status='';
 files:string[]=[];checkpoints:string[]=[];patch?:Review;
 get worktrees(){return this.app.data.runs.filter(r=>r.project===this.project&&r.worktree&&r.writable&&r.status==='completed')}
 get logs(){return this.app.data.runs.filter(r=>r.project===this.project&&r.terminal)}
 get run(){return this.worktrees.find(r=>r.id===this.id)}
 get output(){return this.logs.find(r=>r.id===(this.id||this.commandId))?.terminal}
 get comments(){return this.messages.filter(m=>m.kind==='review'&&m.runId===this.id)}
 get visible(){return this.file?this.diff.split(/(?=^diff --git )/m).find(d=>d.split('\n',1)[0].endsWith(' b/'+this.file.slice(3)))||'':this.diff}
 ngOnChanges(changes:Record<string,unknown>){if(changes['project']&&this.project){this.id=this.commandId='';void this.load()}}
 select(f:string){this.file=f;this.mode='Diff'}
 async load(){
  const seq=++this.seq;
  this.loading=true;this.confirm=false;this.error=this.file=this.diff=this.text=this.status='';this.patch=undefined;this.files=[];this.checkpoints=[];
  try{
   const info=await this.app.request('project-review?project='+encodeURIComponent(this.project));
   if(seq!==this.seq)return;
   this.checkpoints=info.checkpoints;
   if(this.id){
    const patch:Review=await this.app.request('runs/'+this.id+'/review');
    if(seq!==this.seq)return;
    this.patch=patch;this.diff=patch.diff;
    this.files=this.diff.split(/(?=^diff --git )/m).filter(Boolean).map(s=>(s.includes('\nnew file mode')?'A  ':s.includes('\ndeleted file mode')?'D  ':'M  ')+s.split('\n',1)[0].split(' b/').at(-1));
   }else{this.diff=info.diff;this.files=info.files;if(info.truncated)this.error='Large changes require manual Git review.'}
  }catch(e){if(seq===this.seq)this.error=(e as Error).message}
  finally{if(seq===this.seq)this.loading=false;this.cd.markForCheck()}
 }
 async comment(){
  this.busy=true;
  try{await this.app.request('messages',{project:this.project,runId:this.id,to:this.run?.agentId||'user',kind:'review',text:this.text});this.text='';this.changed.emit()}
  catch(e){this.error=(e as Error).message}finally{this.busy=false;this.cd.markForCheck()}
 }
 async merge(){
  if(!this.patch||!this.confirm||this.busy)return;
  this.busy=true;this.confirm=false;
  try{await this.app.request('runs/'+this.id+'/merge',{digest:this.patch.digest,confirm:true});this.id='';this.mode='Diff';await this.load();this.status='Patch applied. Review the working tree before committing.';this.changed.emit()}
  catch(e){this.error=(e as Error).message}finally{this.busy=false;this.cd.markForCheck()}
 }
}

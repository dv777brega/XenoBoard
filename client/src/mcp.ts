import { ChangeDetectionStrategy } from '@angular/core';
import { ChangeDetectorRef, Component, Input, inject } from '@angular/core';
import type { App } from './main';
import { SymbolIcon } from './icons';
import { ProviderBrand } from './provider-brand';
import { Agent } from './models';

interface Server { name: string; url: string; tools: string[] }
interface Catalog { servers: Server[]; digest: string; error: string; extensions:{agentId:string;name:string;valid:boolean}[] }

@Component({changeDetection:ChangeDetectionStrategy.Eager,
  selector: 'x-mcp',
  templateUrl: './mcp.html',
  styleUrl: './mcp.css',
  imports: [SymbolIcon, ProviderBrand],
})
export class Mcp {
  @Input({required:true}) app!: App;
  cd = inject(ChangeDetectorRef);
  catalog?: Catalog;
  error = '';
  notice = '';
  busy = false;
  selected = '';
  pending: string[] = [];
  review = false;
  example = '[{"name":"docs","url":"http://127.0.0.1:9000/mcp","tools":["lookup"]}]';
  get profiles() { return this.app.agents.filter(a=>a.provider === 'claude'); }
  get agent() { return this.profiles.find(a=>a.id === this.selected); }
  get picked() { return this.catalog?.servers.filter(s=>this.pending.includes(s.name)) ?? []; }
  get enabled() { return this.profiles.filter(a=>!!a.mcp || this.catalog?.extensions.some(e=>e.agentId===a.id)).length; }
  get extensions() { return this.catalog?.extensions.filter(e=>e.agentId===this.selected) ?? []; }
  attached(a: Agent) { return a.mcp?.split(':').pop()?.split(',').filter(Boolean) ?? []; }
  choose(id: string) {
    this.selected = id;
    this.review=false;
    this.pending = this.agent ? this.attached(this.agent).filter(n=>this.catalog?.servers.some(s=>s.name===n)) : [];
    this.notice = this.error = '';
  }
  async ngOnInit() {
    try {
      this.catalog = await this.app.request('mcp',undefined,'GET');
      this.choose(this.profiles[0]?.id ?? '');
    } catch { this.error = 'Unable to read the local server configuration.'; }
    finally { this.cd.markForCheck(); }
  }
  toggle(name: string) {
    this.pending=this.pending.includes(name)?this.pending.filter(n=>n!==name):[...this.pending,name];
    this.review=false;
    this.error=this.notice='';
  }
  async save(){
    if(!this.agent || !this.catalog || !this.review || this.busy) return;
    this.busy=true;
    this.error='';
    try {
      await this.app.request('mcp/grants',{agentId:this.agent.id,names:this.pending,digest:this.catalog.digest,confirm:true});
      this.catalog=await this.app.request('mcp');
      await this.app.refresh();
      this.notice=this.pending.length?'Permission saved for future runs.':'Permission revoked for future runs.';
      this.review=false;
    } catch(e) {this.error=e instanceof Error ? e.message : 'Unable to update permissions.'}
    finally {this.busy=false;this.cd.markForCheck()}
  }
}

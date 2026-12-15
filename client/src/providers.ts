import { Component, Input, Output, EventEmitter } from '@angular/core';
import { DecimalPipe, DatePipe, PercentPipe } from '@angular/common';
import { SymbolIcon } from './icons';
import { ProviderBrand } from './provider-brand';
import { Provider, Run, usage, capabilityLabels, authLabel } from './models';

type ObservedProvider = Provider & {
  window?: {type:string; status:string; utilization:number|null; reset:string|null} | null;
};

@Component({
  selector: 'x-providers',
  imports: [SymbolIcon, ProviderBrand, DecimalPipe, DatePipe, PercentPipe],
  templateUrl: './providers.html',
})
export class Providers {
  @Input() providers: ObservedProvider[] = [];
  @Input() runs: Run[] = [];
  @Input() checking = false;
  @Input() error = '';
  @Input() result: Record<string, string> = {};
  @Input() pending = '';
  @Output() configure = new EventEmitter<string>();
  @Output() connect = new EventEmitter<string>();
  @Output() test = new EventEmitter<string>();
  labels = capabilityLabels;
  auth = authLabel;
  filtered = '';
  limited(p: Provider) {return !!p.rateLimitedUntil && Date.parse(p.rateLimitedUntil) > Date.now();}
  state(p: Provider) {
    if (!p.installed) return 'Not installed';
    if (this.limited(p)) return 'Rate limited';
    if (p.authenticated===false) return 'Authentication required';
    if (!p.available) return 'Offline';
    if (p.liveVerified) return 'Live verified';
    if (p.preview) return 'Preview';
    return 'Ready';
  }
  runnable(p:Provider){return p.available && !this.limited(p)}
  get visible() {
    return this.providers.filter((p) => {
      switch(this.filtered){
        case 'available': return this.runnable(p);
        case 'other': return !this.runnable(p);
        case 'verified': return !!p.liveVerified;
        case 'preview': return !!p.preview;
        default: return true;
      }
    });
  }
  get ready() {
    return this.providers.filter((p) => this.runnable(p)).length;
  }
  stats(id: string) {
    return usage(this.runs.filter((r) => r.provider === id));
  }
}

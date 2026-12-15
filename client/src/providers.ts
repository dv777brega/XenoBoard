import { Component, Input, Output, EventEmitter } from '@angular/core';
import { DecimalPipe } from '@angular/common';
import { SymbolIcon } from './icons';
import { ProviderBrand } from './provider-brand';
import { Provider, Run, usage, capabilityLabels, authLabel } from './models';

@Component({
  selector: 'x-providers',
  imports: [SymbolIcon, ProviderBrand, DecimalPipe],
  templateUrl: './providers.html',
})
export class Providers {
  @Input() providers: Provider[] = [];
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
  get visible() {
    return this.providers.filter(
      (p) => !this.filtered || (this.filtered === 'available' ? p.available : !p.available),
    );
  }
  get ready() {
    return this.providers.filter((p) => p.available).length;
  }
  stats(id: string) {
    return usage(this.runs.filter((r) => r.provider === id));
  }
}

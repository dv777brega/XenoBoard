import { Component, Input } from '@angular/core';
import { Icon, SymbolIcon } from './icons';

const brands: Record<string, { color: string; icon: Icon; label: string }> = {
  codex: { color: '#5de6d1', icon: 'Terminal', label: 'Codex' },
  claude: { color: '#ff986f', icon: 'Sparkles', label: 'Claude Code' },
  gemini: { color: '#8cb0ff', icon: 'WandSparkles', label: 'Gemini CLI' },
  copilot: { color: '#bc9bf9', icon: 'Bot', label: 'Copilot CLI' },
  kimi: { color: '#3ad5ff', icon: 'Orbit', label: 'Kimi' },
  ollama: { color: '#c5d2e2', icon: 'Server', label: 'Ollama' },
};

export const labelFor = (key: string) => brands[key]?.label || key;

@Component({
  selector: 'x-provider',
  imports: [SymbolIcon],
  host: { '[style.--brand]': 'brand.color', '[title]': 'brand.label' },
  template: '<x-icon [name]="brand.icon" />@if(!compact){ {{brand.label}} }',
})
export class ProviderBrand {
  @Input() id = 'codex';
  @Input() compact = false;
  get brand() {
    return brands[this.id] ?? { color: '#abb7c7', icon: 'Globe' as Icon, label: this.id };
  }
}

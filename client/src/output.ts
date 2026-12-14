import { Component, Input, inject, ElementRef } from '@angular/core';
import { SymbolIcon } from './icons';

@Component({
  selector: 'x-output',
  imports: [SymbolIcon],
  template: `
    <pre tabindex="0" aria-label="Live output" (scroll)="update()">{{ text }}</pre>
    @if (!following) {
      <button class="follow" (click)="tail()"><x-icon name="ArrowDown" />Latest</button>
    }
  `,
})
export class LiveOutput {
  @Input() text = '';
  following = true;
  host = inject(ElementRef<HTMLElement>);
  get pane() {
    return this.host.nativeElement.querySelector('pre');
  }
  ngOnChanges() {
    if (this.following) requestAnimationFrame(() => this.tail());
  }
  tail() {
    const pane = this.pane;
    if (pane) pane.scrollTop = pane.scrollHeight;
    this.following = true;
  }
  update() {
    const pane = this.pane!;
    this.following = pane.scrollHeight - pane.scrollTop - pane.clientHeight < 24;
  }
}

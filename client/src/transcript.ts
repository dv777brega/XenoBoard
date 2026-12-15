import {
  Component,
  ElementRef,
  Input,
  ViewChild,
  ChangeDetectorRef,
  inject,
  input,
  computed,
} from '@angular/core';
import { SymbolIcon } from './icons';

// Interpolate tokens as text only, including when terminal output contains HTML.
@Component({
  selector: 'x-line',
  template: '@for (t of tokens(); track $index) {<span [class]="t.css">{{t.text}}</span>}',
  styles: [
    `
      :host {
        display: inline;
      }
      span {
        display: inline;
      }
      .keyword {
        color: #b99bfe;
      }
      .literal {
        color: #ffd18b;
      }
      .num {
        color: #77ceff;
      }
      .comment {
        color: #8597b2;
      }
      .match {
        color: #ffefa7;
        background: #5a431b;
      }
    `,
  ],
})
export class CodeLine {
  text = input('');
  term = input('');
  highlight = input(false);
  tokens = computed(() => {
    const text = this.text(),
      term = this.term();
    if (term)
      return text
        .split(new RegExp('(' + term.replace(/[.*+?^${}()|[\]\\]/g, '\\$&') + ')', 'ig'))
        .map((part, i) => ({ text: part, css: i % 2 ? 'match' : '' }));
    if (!this.highlight()) return [{ text, css: '' }];
    const token =
      /("(?:\\.|[^"\\])*"|'(?:\\.|[^'\\])*'|`[^`]*`|\/\/.*|#.*|\b(?:function|interface|async|await|return|if|else|for|while|do|const|var|let|export|import|from|public|private|class|void|new|try|catch|throw|using|static|def|in|of|true|false|null|undefined|echo|git|npm|node|dotnet|test|process|print)\b|\b\d+(?:\.\d+)?\b)/g;
    return text
      .split(token)
      .map((part, i) => ({
        text: part,
        css:
          i % 2
            ? /^['"`]/.test(part)
              ? 'literal'
              : /^[\/#]/.test(part)
                ? 'comment'
                : /^\d/.test(part)
                  ? 'num'
                  : 'keyword'
            : '',
      }));
  });
}

interface Line {
  text: string;
  kind: string;
  highlight: boolean;
}
@Component({
  selector: 'x-transcript',
  imports: [CodeLine, SymbolIcon],
  template: `
    <div
      class="scroll"
      tabindex="0"
      [attr.aria-label]="mode + ' transcript'"
      (scroll)="moved()"
      #container
    >
      <div [style.height.px]="lines.length * 23" class="space">
        <div [style.transform]="'translateY(' + first * 23 + 'px)'">
          @for (line of view; track $index) {
            <div [class]="line.kind">
              <x-line [term]="query" [text]="line.text" [highlight]="line.highlight" />
            </div>
          }
        </div>
      </div>
    </div>
    @if (!follow && !query) {
      <button class="follow" (click)="tail()"><x-icon name="ArrowDown" />Latest</button>
    }
  `,
  styles: [
    `
      :host {
        display: block;
        position: relative;
        min-height: 0;
        height: 100%;
        overflow: hidden;
      }
      .scroll {
        overflow: auto;
        height: 100%;
        padding: 14px 16px;
        scrollbar-gutter: stable;
        overflow-anchor: none;
        scrollbar-color: #394353 transparent;
        scrollbar-width: thin;
      }
      .space {
        font: 13px/23px var(--mono);
        color: #cdd7e5;
        white-space: pre;
        min-width: max-content;
      }
      .space > div > div {
        height: 23px;
      }
      .speaker,
      .agent {
        color: var(--mint);
        font-size: 11px;
        text-transform: uppercase;
        letter-spacing: 0.08em;
      }
      .speaker {
        color: #9eabbe;
      }
      .ask {
        background: #192331;
        color: #eef4fc;
      }
      .command {
        color: #7eead8;
      }
      .add {
        color: #80eabe;
        background: #1e423659;
      }
      .minus,
      .err {
        color: #ff9f9c;
        background: #491e2959;
      }
      .diff {
        color: #93bff9;
        background: #20345255;
      }
      .code {
        background: #0b1018;
      }
      .muted {
        color: #7e8ca3;
      }
    `,
  ],
})
export class Transcript {
  @Input() initialFollow = true;
  @Input() mode = '';
  @Input() text = '';
  @Input() prompt = '';
  @Input() name = '';
  @Input() error = '';
  @Input() query = '';
  @ViewChild('container') container!: ElementRef<HTMLElement>;
  lines: Line[] = [];
  view: Line[] = [];
  first = 0;
  follow = true;
  observer?: ResizeObserver;
  frame = 0;
  width = 90;
  cd = inject(ChangeDetectorRef);
  ngAfterViewInit() {
    this.follow = this.initialFollow;
    this.observer = new ResizeObserver(() => {
      this.rebuild();
    });
    this.observer.observe(this.container.nativeElement);
    this.rebuild();
  }
  ngOnDestroy() {
    this.observer?.disconnect();
    cancelAnimationFrame(this.frame);
  }
  ngOnChanges(changes: Record<string, unknown>) {
    if (changes['query']) this.follow = !this.query;
    if (this.container) this.rebuild();
  }
  rebuild() {
    // Use a fixed-height virtual window with soft wraps to keep very long command output cheap.
    const el = this.container.nativeElement;
    const scroll = el.scrollTop;
    const width = Math.max(12, Math.floor((el.clientWidth - 36) / 8.1));
    const rows: Line[] = [];
    const query = this.query.toLowerCase();
    function add(str: string, role: string) {
      let code = false;
      for (const line of str.replaceAll('\t', '    ').split(/\r?\n/)) {
        const fence = line.trimStart().startsWith('```');
        let kind = role;
        if (fence || code) kind = 'code';
        if (role === 'terminal' && line.startsWith('$ ')) kind = 'command';
        if (role === 'patch')
          kind = line.startsWith('+')
            ? 'add'
            : line.startsWith('-')
              ? 'minus'
              : line.startsWith('@@') || line.startsWith('diff ')
                ? 'diff'
                : '';
        if (fence) code = !code;
        if (query && !line.toLowerCase().includes(query)) continue;
        const highlight = kind === 'code' || role === 'terminal' || role === 'patch';
        if (line.length <= width || query) {
          rows.push({ text: line, kind, highlight });
          continue;
        }
        let offset = 0;
        while (offset < line.length) {
          let end = offset + width;
          if (end < line.length) {
            const space = line.lastIndexOf(' ', end - 1);
            if (space > offset + width * 0.6) end = space + 1;
            if (/[\uD800-\uDBFF]/.test(line[end - 1])) end--;
          }
          rows.push({ text: line.slice(offset, end), kind, highlight });
          offset = end;
        }
      }
    }
    if (this.mode === 'Conversation') {
      add('You', 'speaker');
      add(this.prompt, 'ask');
      add('', '');
      add(this.name, 'agent');
      if (this.text) add(this.text, 'reply');
      if (this.error) {
        add('', '');
        add(this.error, 'err');
      }
    } else add(this.text, this.mode === 'Diff' ? 'patch' : 'terminal');
    this.lines = rows.length ? rows : [{ text: 'No matching lines', kind: 'muted', highlight: false }];
    cancelAnimationFrame(this.frame);
    this.frame = requestAnimationFrame(() => {
      if (this.follow) el.scrollTop = el.scrollHeight;
      else el.scrollTop = query ? 0 : scroll;
      this.window();
    });
    this.window();
  }
  moved() {
    const el = this.container.nativeElement;
    this.follow = !this.query && el.scrollHeight - el.clientHeight - el.scrollTop < 36;
    this.window();
  }
  window() {
    const el = this.container.nativeElement;
    this.first = Math.max(0, Math.floor(el.scrollTop / 23) - 8);
    this.view = this.lines.slice(this.first, this.first + Math.ceil(el.clientHeight / 23) + 17);
    this.cd.markForCheck();
  }
  tail() {
    this.container.nativeElement.scrollTop = this.container.nativeElement.scrollHeight;
    this.follow = true;
  }
}

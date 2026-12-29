import { ChangeDetectionStrategy, Component, input } from '@angular/core';

const paths = {
  home: 'M3 10 12 2l9 8v10a1 1 0 0 1-1 1h-5v-8H9v8H4a1 1 0 0 1-1-1Z',
  devices: 'M11 17H3V4h18v4M8 17v3m-3 0h6m4-9h6v10h-6zM18 19h.1',
  invite: 'M3 5h18v5a2 2 0 0 0 0 4v5H3v-5a2 2 0 0 0 0-4ZM14 5v2m0 4v2m0 4v2',
  approve: 'M12 2c2 2 6 3 9 3v6q0 7-9 11-9-4-9-11V5c3 0 7-1 9-3ZM8 12l3 3 5-6',
  reload: 'M20 9a8.5 8.5 0 1 0-.5 7M20 4v5h-5',
  copy: 'M8 8h12v13H8zM4 16V3h11',
  logout: 'M11 3H4v18h7m-1-9h11m-5-5 5 5-5 5',
  plus: 'M4 12h16M12 4v16',
  arrow: 'm9 5 7 7-7 7',
  close: 'M5 5l14 14M5 19 19 5',
  search: 'M18 10a7.5 7.5 0 1 1-15 0 7.5 7.5 0 0 1 15 0Zm-2 5 6 6',
  network: 'M3 3h7v7H3zM14 14h7v7h-7zM6 14v4h4M14 6h4v4',
  lock: 'M5 10h14v11H5zM8 10V7a4 4 0 1 1 8 0v3m-4 5v2',
  check: 'm4 12 5 5L20 6',
  info: 'M21 12a9 9 0 1 1-18 0 9 9 0 0 1 18 0ZM12 11v5m0-9v.4',
  person: 'M16 7a4 4 0 1 1-8 0 4 4 0 1 1 8 0ZM4 20a8 6 0 0 1 16 0',
  server: 'M3 4h18v6H3zM3 14h18v6H3zM6 7h1m-1 10h1'
};

@Component({
  selector: 'rd-icon',
  changeDetection: ChangeDetectionStrategy.OnPush,
  host: { 'aria-hidden': 'true' },
  template: `<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.65"
    stroke-linecap="round" stroke-linejoin="round"><path [attr.d]="paths[name()]"/></svg>`
})
export class IconComponent {
  readonly paths = paths;
  readonly name = input.required<keyof typeof paths>();
}

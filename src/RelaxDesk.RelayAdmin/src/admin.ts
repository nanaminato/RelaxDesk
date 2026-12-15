import { HttpErrorResponse } from '@angular/common/http';
import { Component, inject, OnDestroy, OnInit, signal } from '@angular/core';
import { AdminApi, Overview, Review } from './admin-api';

@Component({
  selector: 'relay-admin',
  templateUrl: './admin.html',
  host: { '(window:pagehide)': 'lock()' }
})
export class AdminComponent implements OnInit, OnDestroy {
  private readonly api = inject(AdminApi);
  readonly data = signal<Overview | null>(null);
  readonly pending = signal<Review | null>(null);
  readonly secret = signal('');
  readonly notice = signal('');
  readonly busy = signal(false);
  readonly loading = signal(true);
  private timer?: number;
  private generation = 0;

  ngOnInit() {
    void this.run(() => this.reload(), 'initial');
  }

  ngOnDestroy() { this.lock(); }

  lock() {
    ++this.generation;
    window.clearTimeout(this.timer);
    this.pending.set(null);
    this.secret.set('');
    this.data.set(null);
    this.notice.set('');
  }

  private async run(work: () => Promise<void>, mode: 'initial' | 'login' | 'manage' = 'manage') {
    if (this.busy()) return;
    const current = this.generation;
    this.busy.set(true);
    this.notice.set('');
    try {
      await work();
      if (this.data() && current === this.generation) {
        window.clearTimeout(this.timer);
        this.timer = window.setTimeout(() => this.lock(), 15 * 60 * 1000);
      }
    } catch (error) {
      const status = error instanceof HttpErrorResponse ? error.status : 0;
      if (status === 401) {
        this.lock();
        if (mode !== 'initial') this.notice.set(mode === 'login' ?
          '账号、密码或初始化凭证无效。' : '请重新登录管理后台。');
      } else {
        this.notice.set(status === 429 ? '操作过于频繁，请稍后再试。' :
          status === 409 ? '申请已失效或设备无法授权，请重新核对。' :
          '操作失败，请检查管理入口和服务器状态。');
      }
    } finally {
      // A late response must not restore secrets after pagehide or session expiry.
      if (current !== this.generation) {
        this.secret.set('');
        this.pending.set(null);
        this.data.set(null);
      }
      this.busy.set(false);
      this.loading.set(false);
    }
  }

  private async reload() {
    this.data.set(await this.api.overview());
  }

  refresh() { return this.run(() => this.reload()); }

  login(form: HTMLFormElement) {
    const fields = new FormData(form);
    form.reset();
    return this.run(async () => {
      await this.api.login(String(fields.get('user')), String(fields.get('password')), String(fields.get('token')));
      await this.reload();
    }, 'login');
  }

  logout() {
    return this.run(async () => {
      try { await this.api.change('logout'); }
      finally { this.lock(); }
    });
  }

  inspect(input: HTMLInputElement) {
    const code = input.value.toUpperCase();
    this.pending.set(null);
    return this.run(async () => {
      const { fingerprint } = await this.api.inspect(code);
      if (code === input.value.toUpperCase()) this.pending.set({ code, fingerprint });
    });
  }

  decide(action: 'approve' | 'reject', input: HTMLInputElement) {
    const review = this.pending();
    if (!review || review.code !== input.value.toUpperCase()) return;
    return this.run(async () => {
      this.pending.set(null);
      await this.api.decide(action, review);
      input.value = '';
      this.notice.set(action === 'approve' ? '已授权，请返回 Viewer。' : '已拒绝此申请。');
      await this.reload();
    });
  }

  issue() {
    return this.run(async () => {
      this.secret.set('');
      this.secret.set((await this.api.issue()).code);
      await this.reload();
    });
  }

  async copy() {
    try {
      await navigator.clipboard.writeText(this.secret());
      this.notice.set('邀请码已复制。');
    } catch { this.notice.set('无法访问剪贴板，请手动复制邀请码。'); }
  }

  remove(action: 'withdraw' | 'revoke', id: string, label: string) {
    const question = action === 'withdraw' ? '废止邀请码' : '撤销授权';
    if (!window.confirm(question + '？\n' + label)) return;
    return this.run(async () => {
      await this.api.change(action, id);
      this.secret.set('');
      await this.reload();
    });
  }

  date(value: number | string) { return new Date(value).toLocaleString(); }
}

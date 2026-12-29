import { HttpErrorResponse } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, computed, ElementRef, inject, OnDestroy, OnInit, signal, viewChild } from '@angular/core';
import { AdminApi, Overview, AccessMode, Review } from './admin-api';
import { IconComponent } from './icons';
import { RelayArtComponent } from './relay-art';

const pages = [
  { key: 'home', title: '概览' },
  { key: 'devices', title: '控制端' },
  { key: 'invite', title: '邀请码' },
  { key: 'approve', title: '授权申请' }
] as const;

type LoadState = 'loading' | 'ready' | 'signed-out' | 'error';

@Component({
  selector: 'relay-admin',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [IconComponent, RelayArtComponent],
  templateUrl: './admin.html',
  host: {
    '(window:pagehide)': 'lock()',
    '(window:hashchange)': 'navigate()',
    '(document:visibilitychange)': 'onVisibilityChange()'
  }
})
export class AdminComponent implements OnInit, OnDestroy {
  private readonly api = inject(AdminApi);
  readonly data = signal<Overview | null>(null);
  readonly pending = signal<Review | null>(null);
  readonly secret = signal('');
  readonly secretCopied = signal(false);
  readonly confirmDiscardSecret = signal(false);
  readonly notice = signal('');
  readonly busy = signal(false);
  readonly state = signal<LoadState>('loading');
  readonly now = signal(Date.now());
  readonly pages = pages;
  readonly host = location.host;
  readonly page = signal<typeof pages[number]>(this.currentPage());
  readonly query = signal('');
  readonly setup = signal(false);
  readonly modes = {
    Public: { label: '公开模式', member: 'P2P 直连 + 中继回退', guest: 'P2P 直连 + 中继回退',
      note: '所有控制端都可以使用中继带宽，撤销授权不会阻止匿名连接。' },
    Mixed: { label: '混合模式', member: 'P2P 直连 + 中继回退', guest: '仅 P2P 直连',
      note: '访客可以尝试打洞，直连失败时只有已授权设备可使用中继。' },
    Private: { label: '私有模式', member: 'P2P 直连 + 中继回退', guest: '禁止通过此服务器连接',
      note: '控制端必须先获得授权，才能通过此服务器查询设备和发起连接。' },
    P2POnly: { label: '纯 P2P 模式', member: '仅 P2P 直连', guest: '仅 P2P 直连',
      note: '服务器仅提供打洞协商。所有设备直连失败时均无法使用中继。' }
  } satisfies Record<AccessMode, {label: string; member: string; guest: string; note: string}>;
  readonly choices = Object.keys(this.modes) as AccessMode[];
  readonly policy = signal<AccessMode | null>(null);
  readonly error = signal(false);
  readonly confirm = signal<{action: 'withdraw' | 'revoke'; id: string; label: string} | null>(null);
  readonly dialog = viewChild.required<ElementRef<HTMLDialogElement>>('dialog');

  readonly devices = computed(() => {
    const q = this.query().trim().toLowerCase();
    return (this.data()?.viewers ?? [])
      .filter(item => !q || item.fingerprint.toLowerCase().includes(q))
      .map(item => ({ ...item, issuedLabel: this.formatDate(item.issued) }));
  });

  readonly invites = computed(() => {
    const q = this.query().trim().toLowerCase();
    const currentNow = this.now();
    return (this.data()?.invites ?? [])
      .filter(item => !q || item.id.toLowerCase().includes(q))
      .map(item => {
        const expiresMs = item.expires * 1000;
        const diffMs = expiresMs - currentNow;
        const expired = diffMs <= 0;
        const remainingLabel = expired
          ? '已过期'
          : diffMs < 60_000
            ? '剩余不足 1 分钟'
            : `剩余 ${Math.ceil(diffMs / 60_000)} 分钟`;
        return {
          ...item,
          shortId: item.id.slice(0, 12) + '…',
          expiresLabel: this.formatDate(expiresMs),
          expired,
          remainingLabel
        };
      });
  });

  private timer?: number;
  private toastTimer?: number;
  private clockTimer?: number;
  private generation = 0;

  private currentPage() {
    return pages.find(p => p.key === location.hash.slice(1)) ?? pages[0];
  }

  private formatDate(value: number | string) {
    return new Date(value).toLocaleString();
  }

  private showNotice(message: string, isError = false) {
    window.clearTimeout(this.toastTimer);
    this.error.set(isError);
    this.notice.set(message);
    if (message && !isError) {
      this.toastTimer = window.setTimeout(() => {
        if (this.notice() === message && !this.error()) this.notice.set('');
      }, 4000);
    }
  }

  clearNotice() {
    window.clearTimeout(this.toastTimer);
    this.notice.set('');
  }

  navigate() {
    this.forceDismiss();
    this.page.set(this.currentPage());
    this.query.set('');
    this.pending.set(null);
    this.clearNotice();
    window.scrollTo(0, 0);
  }

  requestDismiss() {
    if (this.secret() && !this.secretCopied() && !this.confirmDiscardSecret()) {
      this.confirmDiscardSecret.set(true);
      this.showNotice('尚未复制邀请码，关闭后将无法再次查看。请先复制，或再次点击“仍要关闭”。', true);
      return;
    }
    this.forceDismiss();
  }

  forceDismiss() {
    this.dialog().nativeElement.close();
    this.secret.set('');
    this.secretCopied.set(false);
    this.confirmDiscardSecret.set(false);
    this.confirm.set(null);
    this.policy.set(null);
    this.clearNotice();
  }

  ngOnInit() {
    this.clockTimer = window.setInterval(() => {
      if (this.data()) this.now.set(Date.now());
    }, 30_000);
    void this.run(() => this.reload(), 'initial');
  }

  ngOnDestroy() {
    window.clearTimeout(this.timer);
    window.clearTimeout(this.toastTimer);
    window.clearInterval(this.clockTimer);
  }

  onVisibilityChange() {
    if (document.visibilityState === 'visible' && this.data() && !this.busy() &&
        !this.secret() && !this.confirm() && !this.policy()) {
      this.now.set(Date.now());
      void this.refresh();
    }
  }

  lock() {
    ++this.generation;
    window.clearTimeout(this.timer);
    this.pending.set(null);
    this.forceDismiss();
    this.setup.set(false);
    this.query.set('');
    this.data.set(null);
    this.state.set('signed-out');
    this.clearNotice();
  }

  retryInitial() {
    this.state.set('loading');
    return this.run(() => this.reload(), 'initial');
  }

  private async run(work: () => Promise<void>, mode: 'initial' | 'login' | 'manage' = 'manage') {
    if (this.busy()) return;
    const current = this.generation;
    this.busy.set(true);
    this.error.set(false);
    this.clearNotice();
    try {
      await work();
      if (this.data() && current === this.generation) {
        this.state.set('ready');
        window.clearTimeout(this.timer);
        this.timer = window.setTimeout(() => this.lock(), 15 * 60 * 1000);
      }
    } catch (error) {
      const status = error instanceof HttpErrorResponse ? error.status : 0;
      if (status === 401) {
        this.lock();
        if (mode !== 'initial') {
          this.showNotice(mode === 'login' ? '账号、密码或初始化凭证无效。' : '请重新登录管理后台。', true);
        }
      } else {
        const message = status === 429 ? '操作过于频繁，请稍后再试。' :
          status === 403 && this.policy() ? '请核对管理员密码和管理入口。' :
          status === 409 && this.policy() ? '访问模式已被修改，请刷新后重试。' :
          status === 409 ? '申请已失效或设备无法授权，请重新核对。' :
          '操作失败，请检查管理入口和服务器状态。';
        this.showNotice(message, true);
        if (mode === 'initial' && !this.data()) {
          this.state.set('error');
        }
      }
    } finally {
      // A late response must not restore secrets after pagehide or session expiry.
      if (current !== this.generation) {
        this.secret.set('');
        this.secretCopied.set(false);
        this.confirmDiscardSecret.set(false);
        this.pending.set(null);
        this.data.set(null);
      }
      this.busy.set(false);
    }
  }

  private async reload() {
    this.data.set(await this.api.overview());
    this.now.set(Date.now());
  }

  refresh() { return this.run(() => this.reload()); }

  editMode(select: HTMLSelectElement, current: AccessMode) {
    const mode = this.choices.find(key => key === select.value);
    select.value = current;
    if (!mode || mode === current) return;
    this.clearNotice();
    this.policy.set(mode);
    this.dialog().nativeElement.showModal();
  }

  savePolicy(form: HTMLFormElement) {
    const change = this.policy();
    const overview = this.data();
    if (!change || !overview) return;
    const password = String(new FormData(form).get('password') ?? '');
    return this.run(async () => {
      await this.api.setMode(change, overview.mode, password);
      form.reset();
      this.forceDismiss();
      this.showNotice('访问模式已保存，对新连接生效。');
      await this.reload();
    });
  }

  login(form: HTMLFormElement) {
    const fields = new FormData(form);
    return this.run(async () => {
      await this.api.login(String(fields.get('user')), String(fields.get('password')), String(fields.get('token') ?? ''));
      form.reset();
      this.setup.set(false);
      await this.reload();
    }, 'login');
  }

  logout() {
    return this.run(async () => {
      try { await this.api.change('logout'); }
      finally { this.lock(); }
    });
  }

  normalizeCode(input: HTMLInputElement) {
    const normalized = input.value.replace(/[\s-]+/g, '').toUpperCase().slice(0, 8);
    if (input.value !== normalized) input.value = normalized;
    this.pending.set(null);
  }

  inspect(input: HTMLInputElement) {
    this.normalizeCode(input);
    const code = input.value;
    this.pending.set(null);
    return this.run(async () => {
      const { fingerprint } = await this.api.inspect(code);
      if (input.isConnected && code === input.value.replace(/[\s-]+/g, '').toUpperCase()) {
        this.pending.set({ code, fingerprint });
      }
    });
  }

  decide(action: 'approve' | 'reject', input: HTMLInputElement) {
    const review = this.pending();
    if (!review || review.code !== input.value.replace(/[\s-]+/g, '').toUpperCase()) return;
    return this.run(async () => {
      this.pending.set(null);
      await this.api.decide(action, review);
      input.value = '';
      this.showNotice(action === 'approve' ? '已授权，请返回 Viewer。' : '已拒绝此申请。');
      await this.reload();
    });
  }

  issue() {
    return this.run(async () => {
      const generation = this.generation;
      const result = await this.api.issue();
      if (generation !== this.generation) return;
      this.secretCopied.set(false);
      this.confirmDiscardSecret.set(false);
      this.secret.set(result.code);
      this.dialog().nativeElement.showModal();
      await this.reload();
    });
  }

  async copySecret() {
    if (await this.copy(this.secret(), '邀请码已复制。')) {
      this.secretCopied.set(true);
      this.confirmDiscardSecret.set(false);
    }
  }

  async copy(text: string, message: string) {
    try {
      await navigator.clipboard.writeText(text);
      this.showNotice(message, false);
      return true;
    } catch {
      this.showNotice('无法访问剪贴板，请手动复制。', true);
      return false;
    }
  }

  remove(action: 'withdraw' | 'revoke', id: string, label: string) {
    this.clearNotice();
    this.confirm.set({ action, id, label });
    this.dialog().nativeElement.showModal();
  }

  confirmRemoval() {
    const item = this.confirm();
    if (!item) return;
    return this.run(async () => {
      await this.api.change(item.action, item.id);
      this.forceDismiss();
      this.showNotice(item.action === 'withdraw' ? '邀请码已废止。' : '已撤销控制端授权。');
      await this.reload();
    });
  }
}

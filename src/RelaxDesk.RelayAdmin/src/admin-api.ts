import { HttpClient } from '@angular/common/http';
import { inject, Injectable } from '@angular/core';
import { firstValueFrom } from 'rxjs';

export interface Overview {
  server: string;
  mode: AccessMode;
  invites: { id: string; expires: number }[];
  viewers: { id: string; issued: string; fingerprint: string }[];
}

export interface Review {
  code: string;
  fingerprint: string;
}

export type AccessMode = 'Public' | 'Mixed' | 'Private' | 'P2POnly';

@Injectable({ providedIn: 'root' })
export class AdminApi {
  private readonly http = inject(HttpClient);

  private post<T>(path: 'login' | 'manage' | 'policy', body: object) {
    return firstValueFrom(this.http.post<T>('/admin/' + path, body, {
      headers: { 'X-RelaxDesk-Admin': '1' },
      redirect: 'error',
      timeout: 15000
    }));
  }

  login(user: string, password: string, token: string) {
    return this.post<void>('login', { user, password, token });
  }

  overview() {
    return this.post<Overview>('manage', { action: 'overview', id: '' });
  }

  setMode(mode: AccessMode, expected: AccessMode, password: string) {
    return this.post<void>('policy', { mode, expected, password });
  }

  issue() {
    return this.post<{ code: string }>('manage', { action: 'issue', id: '' });
  }

  inspect(id: string) {
    return this.post<{ fingerprint: string }>('manage', { action: 'inspect', id });
  }

  decide(action: 'approve' | 'reject', review: Review) {
    return this.post('manage', { action, id: review.code, fingerprint: review.fingerprint });
  }

  change(action: 'withdraw' | 'revoke' | 'logout', id = '') {
    return this.post<void>('manage', { action, id });
  }
}

import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { inject, Injectable, signal } from '@angular/core';
import type { User, UserManager } from 'oidc-client-ts';
import { firstValueFrom } from 'rxjs';

type CheckoutWebConfig = { enabled: false } | {
  enabled: true;
  authority: string;
  clientId: string;
  scope: string;
};

@Injectable({ providedIn: 'root' })
export class CheckoutSession {
  private readonly http = inject(HttpClient);
  private readonly state = signal<'loading' | 'disabled' | 'ready' | 'unavailable'>('loading');
  private readonly currentUser = signal<User | null>(null);
  private manager?: UserManager;

  readonly availability = this.state.asReadonly();
  readonly user = this.currentUser.asReadonly();

  async initialize(): Promise<void> {
    const config = await firstValueFrom(this.http.get<CheckoutWebConfig>('/api/checkout/web-config'))
      .catch(() => null);
    if (!config?.enabled) {
      this.state.set(config ? 'disabled' : 'unavailable');
      return;
    }

    try {
      const { UserManager, WebStorageStateStore } = await import('oidc-client-ts');
      this.manager = new UserManager({
        authority: config.authority,
        client_id: config.clientId,
        redirect_uri: new URL('/auth/callback', window.location.origin).href,
        response_type: 'code',
        scope: config.scope,
        automaticSilentRenew: false,
        loadUserInfo: false,
        stateStore: new WebStorageStateStore({ store: window.sessionStorage }),
        userStore: new WebStorageStateStore({ prefix: 'kelid.oidc.', store: window.sessionStorage }),
      });
      this.manager.events.addAccessTokenExpired(() => this.currentUser.set(null));
    } catch (error) {
      this.state.set('unavailable');
      throw error;
    }

    try {
      if (window.location.pathname === '/auth/callback') {
        try {
          this.setUser(await this.manager.signinRedirectCallback(window.location.href));
        } finally {
          window.history.replaceState(null, '', '/#top-up');
        }
      } else {
        this.setUser(await this.manager.getUser());
      }
    } finally {
      this.state.set('ready');
    }
  }

  async signIn(): Promise<void> {
    await this.manager?.signinRedirect();
  }

  async forgetUser(): Promise<void> {
    this.currentUser.set(null);
    await this.manager?.removeUser();
  }

  authorization(): { headers: { Authorization: string } } {
    const token = this.user()?.access_token;
    if (!token) throw new HttpErrorResponse({ status: 401 });
    return { headers: { Authorization: `Bearer ${token}` } };
  }

  private setUser(user: User | null): void {
    this.currentUser.set(user && !user.expired && user.access_token && user.profile.sub ? user : null);
  }
}

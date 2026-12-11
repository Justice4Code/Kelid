import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { Component, computed, inject, input, signal } from '@angular/core';
import type { OnInit } from '@angular/core';
import { firstValueFrom } from 'rxjs';
import type { CatalogLanguage } from '../catalog/catalog';
import { CheckoutSession } from './checkout-session';
import { checkoutCopy, isPaymentOutcome } from './checkout-payment';
import type { CheckoutInvoice, InvoiceStatus, PaymentOutcome } from './checkout-payment';
import type { CheckoutDisplayCurrency } from './top-up-quote';

type CheckoutNotice = PaymentOutcome | 'signInFailed' | 'signInExpired' | 'requestFailed' | 'invoiceConflict';

const pageSize = 10;
const uuid = /^[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}$/i;
const returnInvoiceKey = 'kelid.checkout.return.invoice';
const returnOutcomeKey = 'kelid.checkout.return.outcome';

@Component({
  selector: 'kelid-checkout-payment',
  templateUrl: './checkout-payment.component.html',
})
export class CheckoutPaymentComponent implements OnInit {
  readonly language = input.required<CatalogLanguage>();
  readonly amountUsd = input<number | null>(null);
  readonly currency = input.required<CheckoutDisplayCurrency>();

  protected readonly session = inject(CheckoutSession);
  protected readonly copy = computed(() => checkoutCopy[this.language()]);
  protected readonly balance = signal<number | null>(null);
  protected readonly invoice = signal<CheckoutInvoice | null>(null);
  protected readonly recent = signal<CheckoutInvoice[]>([]);
  protected readonly hasMore = signal(false);
  protected readonly busy = signal(false);
  protected readonly notice = signal<CheckoutNotice | null>(null);
  protected readonly canCreate = computed(() => {
    const active = this.invoice();
    return this.amountUsd() !== null &&
      !(active?.status === 'awaitingPayment' && active.quote.amountUsd === this.amountUsd());
  });
  protected readonly paymentUrl = computed(() => {
    const invoice = this.invoice();
    if (invoice?.status !== 'awaitingPayment' || !invoice.paymentUrl) return null;

    const url = URL.parse(invoice.paymentUrl);
    return url?.protocol === 'https:' &&
      ['sandbox.zarinpal.com', 'payment.zarinpal.com'].includes(url.host) &&
      !url.username && !url.password && url.pathname.startsWith('/pg/StartPay/')
      ? url.href : null;
  });

  private readonly http = inject(HttpClient);
  private nextOffset = 0;
  private readonly locale = computed(() => this.language() === 'fa' ? 'fa-IR' : 'en-US');
  private readonly usd = computed(() => new Intl.NumberFormat(this.locale(), {
    style: 'currency', currency: 'USD', maximumFractionDigits: 8,
  }));
  private readonly localAmount = computed(() => new Intl.NumberFormat(this.locale(), { maximumFractionDigits: 8 }));
  private readonly dateTime = computed(() => new Intl.DateTimeFormat(this.locale(), {
    dateStyle: 'medium', timeStyle: 'short',
  }));

  ngOnInit(): void {
    this.rememberReturn();
    void this.initialize();
  }

  protected async signIn(): Promise<void> {
    if (this.busy()) return;
    this.busy.set(true);
    this.notice.set(null);
    try {
      await this.session.signIn();
    } catch {
      this.notice.set('signInFailed');
    } finally {
      this.busy.set(false);
    }
  }

  protected async signOut(): Promise<void> {
    await this.run(async () => {
      await this.session.forgetUser();
      this.invoice.set(null);
      this.recent.set([]);
      this.balance.set(null);
      this.clearReturn();
    });
  }

  protected async createInvoice(): Promise<void> {
    const amountUsd = this.amountUsd();
    const owner = this.session.user()?.profile.sub;
    if (amountUsd === null || !owner || !this.canCreate()) return;

    await this.run(async () => {
      const requestKey = `kelid.checkout.request.${owner}.${amountUsd}`;
      const requestId = sessionStorage.getItem(requestKey) ?? crypto.randomUUID();
      sessionStorage.setItem(requestKey, requestId);
      try {
        const invoice = await firstValueFrom(this.http.post<CheckoutInvoice>('/api/checkout/invoices',
          { amountUsd, requestId }, this.session.authorization()));
        sessionStorage.removeItem(requestKey);
        this.invoice.set(invoice);
        sessionStorage.setItem(this.activeKey(), invoice.id);
        await this.loadWalletAndRecent(invoice.id);
      } catch (error) {
        if (error instanceof HttpErrorResponse && error.status === 409) {
          sessionStorage.removeItem(requestKey);
          this.notice.set('invoiceConflict');
          return;
        }
        throw error;
      }
    });
  }

  protected async refresh(): Promise<void> {
    await this.run(() => this.loadWalletAndRecent(this.invoice()?.id));
  }

  protected async checkPayment(): Promise<void> {
    const invoice = this.invoice();
    if (!invoice) return;

    await this.run(async () => {
      try {
        const result = await firstValueFrom(this.http.post<{ status: InvoiceStatus | PaymentOutcome; invoice: CheckoutInvoice }>(
          `/api/checkout/invoices/${invoice.id}/verify`, {}, this.session.authorization(),
        ));
        this.invoice.set(result.invoice);
        await this.loadWalletAndRecent(result.invoice.id);
        if (isPaymentOutcome(result.status)) this.notice.set(result.status);
      } catch (error) {
        if (error instanceof HttpErrorResponse && error.status === 503) {
          this.notice.set('verificationUnavailable');
          return;
        }
        throw error;
      }
    });
  }

  protected async loadMore(): Promise<void> {
    await this.run(async () => {
      const existing = this.recent();
      const next = await this.fetchPage(this.nextOffset);
      this.nextOffset += next.length;
      const seen = new Set(existing.map((invoice) => invoice.id));
      this.recent.set([...existing, ...next.filter((invoice) => !seen.has(invoice.id))]);
      this.hasMore.set(next.length === pageSize);
    });
  }

  protected select(invoice: CheckoutInvoice): void {
    this.invoice.set(invoice);
    this.notice.set(null);
    sessionStorage.setItem(this.activeKey(), invoice.id);
  }

  protected openPayment(event: MouseEvent, invoice: CheckoutInvoice): void {
    if (Date.parse(invoice.quote.expiresAtUtc) <= Date.now()) {
      event.preventDefault();
      void this.refresh();
    }
  }

  protected formatUsd(amount: number): string {
    return this.usd().format(amount);
  }

  protected formatLocalAmount(amount: number): string {
    return this.localAmount().format(amount);
  }

  protected formatDate(value: string): string {
    return this.dateTime().format(new Date(value));
  }

  private async initialize(): Promise<void> {
    try {
      await this.session.initialize();
    } catch {
      this.notice.set('signInFailed');
    }

    const outcome = this.readSession(returnOutcomeKey);
    if (isPaymentOutcome(outcome)) this.notice.set(outcome);
    if (!this.session.user()) return;

    const requested = this.readSession(returnInvoiceKey) ?? this.readSession(this.activeKey());
    await this.run(async () => {
      await this.loadWalletAndRecent(requested ?? undefined);
      if (isPaymentOutcome(outcome)) this.notice.set(outcome);
      this.clearReturn();
    });
  }

  private async loadWalletAndRecent(selectedId?: string): Promise<void> {
    const [wallet, page] = await Promise.all([
      firstValueFrom(this.http.get<{ balanceUsd: number }>('/api/checkout/wallet', this.session.authorization())),
      this.fetchPage(0),
    ]);
    this.balance.set(wallet.balanceUsd);
    this.recent.set(page);
    this.nextOffset = page.length;
    this.hasMore.set(page.length === pageSize);

    let active = page.find((invoice) => invoice.id === selectedId);
    if (!active && selectedId && uuid.test(selectedId)) {
      active = await firstValueFrom(this.http.get<CheckoutInvoice>(
        `/api/checkout/invoices/${selectedId}`, this.session.authorization(),
      )).catch((error: unknown) => {
        if (error instanceof HttpErrorResponse && error.status === 404) return undefined;
        throw error;
      });
    }
    active ??= page[0];
    this.invoice.set(active ?? null);
    if (active) sessionStorage.setItem(this.activeKey(), active.id);
  }

  private fetchPage(offset: number): Promise<CheckoutInvoice[]> {
    return firstValueFrom(this.http.get<CheckoutInvoice[]>('/api/checkout/invoices', {
      ...this.session.authorization(), params: { limit: pageSize, offset },
    }));
  }

  private activeKey(): string {
    return `kelid.checkout.active.${this.session.user()?.profile.sub}`;
  }

  private rememberReturn(): void {
    const url = new URL(window.location.href);
    const outcome = url.searchParams.get('checkoutResult');
    if (!outcome) return;

    const id = url.searchParams.get('invoice');
    try {
      if (id && uuid.test(id)) sessionStorage.setItem(returnInvoiceKey, id);
      else sessionStorage.removeItem(returnInvoiceKey);
      if (isPaymentOutcome(outcome)) sessionStorage.setItem(returnOutcomeKey, outcome);
      else sessionStorage.removeItem(returnOutcomeKey);
    } catch {
      // The public preview also works when session storage is disabled.
    } finally {
      url.searchParams.delete('checkoutResult');
      url.searchParams.delete('invoice');
      window.history.replaceState(null, '', url.href);
    }
  }

  private clearReturn(): void {
    sessionStorage.removeItem(returnInvoiceKey);
    sessionStorage.removeItem(returnOutcomeKey);
  }

  private readSession(key: string): string | null {
    try {
      return sessionStorage.getItem(key);
    } catch {
      return null;
    }
  }

  private async run(action: () => Promise<void>): Promise<void> {
    if (this.busy()) return;

    this.busy.set(true);
    this.notice.set(null);
    try {
      await action();
    } catch (error) {
      if (error instanceof HttpErrorResponse && error.status === 401) {
        await this.session.forgetUser().catch(() => undefined);
        this.notice.set('signInExpired');
      } else {
        this.notice.set('requestFailed');
      }
    } finally {
      this.busy.set(false);
    }
  }
}

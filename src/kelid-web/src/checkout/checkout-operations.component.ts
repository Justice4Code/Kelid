import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { Component, computed, effect, inject, input, output, signal, untracked } from '@angular/core';
import { firstValueFrom } from 'rxjs';
import type { CatalogLanguage } from '../catalog/catalog';
import { operationsCopy } from './checkout-operations';
import type { CheckoutOperationsSummary, FulfilledTopUp } from './checkout-operations';
import { checkoutCopy } from './checkout-payment';
import type { CheckoutInvoice } from './checkout-payment';
import { CheckoutSession } from './checkout-session';
import { normalizeDecimalInput } from './top-up-quote';

type OperationsError = 'invalidFunding' | 'fundingConflict' | 'rateUnavailable' | 'loadFailed' | 'confirmFailed';
const pageSize = 10;

@Component({
  selector: 'kelid-checkout-operations',
  templateUrl: './checkout-operations.component.html',
})
export class CheckoutOperationsComponent {
  readonly language = input.required<CatalogLanguage>();
  readonly access = output<boolean>();

  protected readonly text = computed(() => operationsCopy[this.language()]);
  protected readonly checkoutText = computed(() => checkoutCopy[this.language()]);
  protected readonly summary = signal<CheckoutOperationsSummary | null>(null);
  protected readonly pending = signal<CheckoutInvoice[]>([]);
  protected readonly completed = signal<FulfilledTopUp[]>([]);
  protected readonly amounts = signal<Record<string, string>>({});
  protected readonly hasMorePending = signal(false);
  protected readonly hasMoreCompleted = signal(false);
  protected readonly busy = signal(false);
  protected readonly error = signal<OperationsError | null>(null);
  protected readonly confirmed = signal(false);

  private readonly http = inject(HttpClient);
  private readonly session = inject(CheckoutSession);
  private pendingOffset = 0;
  private completedOffset = 0;
  private readonly locale = computed(() => this.language() === 'fa' ? 'fa-IR' : 'en-US');
  private readonly money = computed(() => new Intl.NumberFormat(this.locale(), {
    style: 'currency', currency: 'USD', maximumFractionDigits: 8,
  }));
  private readonly integers = computed(() => new Intl.NumberFormat(this.locale()));
  private readonly dateTime = computed(() => new Intl.DateTimeFormat(this.locale(), {
    dateStyle: 'medium', timeStyle: 'short',
  }));

  constructor() {
    effect(() => {
      const user = this.session.user();
      untracked(() => {
        this.clear();
        if (user) void this.refresh();
      });
    });
  }

  protected async refresh(): Promise<void> {
    await this.run((current) => this.reload(current));
  }

  protected edit(invoiceId: string, value: string): void {
    this.amounts.update((amounts) => ({ ...amounts, [invoiceId]: value }));
  }

  protected async confirm(event: Event, invoice: CheckoutInvoice): Promise<void> {
    event.preventDefault();
    if (this.busy()) return;

    const netFundingUsd = normalizeDecimalInput(this.amounts()[invoice.id] ?? '');
    if (!/^\d{1,15}(?:\.\d{1,8})?$/.test(netFundingUsd) || !/[1-9]/.test(netFundingUsd)) {
      this.error.set('invalidFunding');
      return;
    }

    await this.run(async (current) => {
      await firstValueFrom(this.http.post(`/api/checkout/invoices/${invoice.id}/fulfill`,
        { netFundingUsd }, this.session.authorization()));
      if (!current()) return;

      this.confirmed.set(true);
      this.pending.update((items) => items.filter((item) => item.id !== invoice.id));
      try {
        await this.reload(current);
      } catch {
        if (current()) this.error.set('loadFailed');
      }
    }, 'confirmFailed');
  }

  protected async loadMorePending(): Promise<void> {
    await this.run(async (current) => {
      const page = await this.requestPage<CheckoutInvoice>('fulfillment-queue', this.pendingOffset);
      if (!current()) return;

      this.pendingOffset += page.length;
      this.hasMorePending.set(page.length === pageSize);
      this.pending.update((items) => appendNew(items, page));
    });
  }

  protected async loadMoreCompleted(): Promise<void> {
    await this.run(async (current) => {
      const page = await this.requestPage<FulfilledTopUp>('fulfilled-top-ups', this.completedOffset);
      if (!current()) return;

      this.completedOffset += page.length;
      this.hasMoreCompleted.set(page.length === pageSize);
      this.completed.update((items) => appendNew(items, page));
    });
  }

  protected usd(value: number): string {
    return this.money().format(value);
  }

  protected integer(value: number | string): string {
    return this.integers().format(typeof value === 'string' ? BigInt(value) : value);
  }

  protected date(value: string): string {
    return this.dateTime().format(new Date(value));
  }

  private async reload(current: () => boolean): Promise<void> {
    const summary = await firstValueFrom(this.http.get<CheckoutOperationsSummary>(
      '/api/checkout/operations-summary', this.session.authorization(),
    ));
    if (!current()) return;

    this.summary.set(summary);
    this.access.emit(true);
    const [pending, completed] = await Promise.all([
      this.requestPage<CheckoutInvoice>('fulfillment-queue', 0),
      this.requestPage<FulfilledTopUp>('fulfilled-top-ups', 0),
    ]);
    if (!current()) return;

    this.pending.set(pending);
    this.completed.set(completed);
    this.pendingOffset = pending.length;
    this.completedOffset = completed.length;
    this.hasMorePending.set(pending.length === pageSize);
    this.hasMoreCompleted.set(completed.length === pageSize);
  }

  private requestPage<T>(path: 'fulfillment-queue' | 'fulfilled-top-ups', offset: number): Promise<T[]> {
    return firstValueFrom(this.http.get<T[]>(`/api/checkout/${path}`, {
      ...this.session.authorization(), params: { offset, limit: pageSize },
    }));
  }

  private async run(
    action: (current: () => boolean) => Promise<void>,
    fallback: 'loadFailed' | 'confirmFailed' = 'loadFailed',
  ): Promise<void> {
    const user = this.session.user();
    if (!user || this.busy()) return;

    const current = () => this.session.user() === user;
    this.busy.set(true);
    this.error.set(null);
    this.confirmed.set(false);
    try {
      await action(current);
    } catch (error) {
      if (!current()) return;
      if (error instanceof HttpErrorResponse && (error.status === 401 || error.status === 403)) {
        this.clear();
      } else if (fallback === 'confirmFailed' && error instanceof HttpErrorResponse && error.status === 409) {
        this.error.set('fundingConflict');
      } else if (fallback === 'confirmFailed' && error instanceof HttpErrorResponse && error.status === 503) {
        this.error.set('rateUnavailable');
      } else {
        this.error.set(fallback);
      }
    } finally {
      if (current()) this.busy.set(false);
    }
  }

  private clear(): void {
    this.summary.set(null);
    this.pending.set([]);
    this.completed.set([]);
    this.amounts.set({});
    this.hasMorePending.set(false);
    this.hasMoreCompleted.set(false);
    this.busy.set(false);
    this.error.set(null);
    this.confirmed.set(false);
    this.access.emit(false);
  }
}

function appendNew<T extends { id: string }>(existing: T[], next: T[]): T[] {
  const seen = new Set(existing.map((item) => item.id));
  return [...existing, ...next.filter((item) => !seen.has(item.id))];
}

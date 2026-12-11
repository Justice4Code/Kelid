import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { Component, computed, inject, input, signal } from '@angular/core';
import { toSignal } from '@angular/core/rxjs-interop';
import { catchError, map, of, startWith, Subject, switchMap } from 'rxjs';
import type { CatalogLanguage } from '../catalog/catalog';
import { CheckoutPaymentComponent } from './checkout-payment.component';
import { parseTopUpAmount, topUpCopy } from './top-up-quote';
import type { CheckoutDisplayCurrency, TopUpQuote } from './top-up-quote';

type QuoteError = 'invalid' | 'amountOutOfRange' | 'rateUnavailable' | 'requestFailed';
const displayCurrencyKey = 'kelid.checkout.displayCurrency';

type QuoteState =
  | { status: 'idle' | 'loading' }
  | { status: 'error'; message: QuoteError }
  | { status: 'ready'; quote: TopUpQuote };

@Component({
  selector: 'kelid-top-up-quote',
  imports: [CheckoutPaymentComponent],
  templateUrl: './top-up-quote.component.html',
})
export class TopUpQuoteComponent {
  readonly language = input.required<CatalogLanguage>();
  protected readonly copy = computed(() => topUpCopy[this.language()]);
  protected readonly amount = signal('');
  protected readonly currency = signal<CheckoutDisplayCurrency>(this.savedCurrency());

  private readonly http = inject(HttpClient);
  private readonly requests = new Subject<{ amountUsd: string } | { state: QuoteState }>();
  private readonly locale = computed(() => this.language() === 'fa' ? 'fa-IR' : 'en-US');
  private readonly usd = computed(() => new Intl.NumberFormat(this.locale(), {
    style: 'currency',
    currency: 'USD',
  }));
  private readonly amounts = computed(() => new Intl.NumberFormat(this.locale(), {
    maximumFractionDigits: 8,
  }));
  private readonly dateTime = computed(() => new Intl.DateTimeFormat(this.locale(), {
    dateStyle: 'medium',
    timeStyle: 'short',
  }));

  protected readonly state = toSignal(this.requests.pipe(
    switchMap((request) => {
      if ('state' in request) {
        return of(request.state);
      }

      return this.http.get<TopUpQuote>('/api/checkout/top-up-quote', {
        params: { amountUsd: request.amountUsd },
      }).pipe(
        map((quote): QuoteState => Number.isSafeInteger(quote.amountIrr)
          ? { status: 'ready', quote }
          : { status: 'error', message: 'amountOutOfRange' }),
        catchError((error: unknown) => of<QuoteState>({ status: 'error', message: this.getError(error) })),
        startWith<QuoteState>({ status: 'loading' }),
      );
    }),
  ), { initialValue: { status: 'idle' } as QuoteState });

  protected readonly quotedAmount = computed(() => {
    const state = this.state();
    return state.status === 'ready' ? state.quote.amountUsd : null;
  });

  protected editAmount(value: string): void {
    this.amount.set(value);
    this.requests.next({ state: { status: 'idle' } });
  }

  protected chooseCurrency(value: string): void {
    const currency = value === 'toman' ? 'toman' : 'irr';
    this.currency.set(currency);
    try {
      sessionStorage.setItem(displayCurrencyKey, currency);
    } catch {
      // The selected unit still applies on this page.
    }
  }

  protected submit(event: Event): void {
    event.preventDefault();
    const amountUsd = parseTopUpAmount(this.amount());
    this.requests.next(amountUsd === null
      ? { state: { status: 'error', message: 'invalid' } }
      : { amountUsd });
  }

  protected formatUsd(amount: number): string {
    return this.usd().format(amount);
  }

  protected formatLocalAmount(amount: number): string {
    return this.amounts().format(amount);
  }

  protected formatExpiration(value: string): string {
    return this.dateTime().format(new Date(value));
  }

  private savedCurrency(): CheckoutDisplayCurrency {
    try {
      return sessionStorage.getItem(displayCurrencyKey) === 'toman' ? 'toman' : 'irr';
    } catch {
      return 'irr';
    }
  }

  private getError(error: unknown): QuoteError {
    if (error instanceof HttpErrorResponse) {
      switch (error.status) {
        case 400: return 'amountOutOfRange';
        case 503: return 'rateUnavailable';
      }
    }

    return 'requestFailed';
  }
}

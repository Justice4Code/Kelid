import { HttpClient } from '@angular/common/http';
import { DOCUMENT, Component, computed, effect, inject, signal } from '@angular/core';
import { toObservable, toSignal } from '@angular/core/rxjs-interop';
import { catchError, map, of, startWith, switchMap } from 'rxjs';
import { TopUpQuoteComponent } from '../checkout/top-up-quote.component';
import { CheckoutOperationsComponent } from '../checkout/checkout-operations.component';
import { operationsCopy } from '../checkout/checkout-operations';
import { topUpCopy } from '../checkout/top-up-quote';
import { catalogCopy, filterModels } from './catalog';
import type { CatalogLanguage, CatalogModel, CatalogResponse } from './catalog';

type CatalogState =
  | { status: 'loading' | 'error' }
  | { status: 'ready'; models: CatalogModel[] };

@Component({
  selector: 'kelid-catalog',
  imports: [TopUpQuoteComponent, CheckoutOperationsComponent],
  templateUrl: './catalog.component.html',
})
export class CatalogComponent {
  private readonly http = inject(HttpClient);
  private readonly document = inject(DOCUMENT);
  private readonly reloadCount = signal(0);

  protected readonly language = signal<CatalogLanguage>(this.savedLanguage());
  protected readonly search = signal('');
  protected readonly capability = signal('');
  protected readonly copy = computed(() => catalogCopy[this.language()]);
  protected readonly topUpTitle = computed(() => topUpCopy[this.language()].title);
  protected readonly operationsTitle = computed(() => operationsCopy[this.language()].title);
  protected readonly canOperate = signal(false);
  private readonly request = computed(() => ({
    language: this.language(),
    reloadCount: this.reloadCount(),
  }));
  protected readonly state = toSignal(
    toObservable(this.request).pipe(
      switchMap(({ language }) =>
        this.http.get<CatalogResponse>('/api/catalog/models', { params: { language } }).pipe(
          map(({ models }): CatalogState => ({ status: 'ready', models })),
          catchError(() => of<CatalogState>({ status: 'error' })),
          startWith<CatalogState>({ status: 'loading' }),
        ),
      ),
    ),
    { initialValue: { status: 'loading' } as CatalogState },
  );
  private readonly models = computed(() => {
    const state = this.state();
    return state.status === 'ready' ? state.models : [];
  });
  protected readonly capabilities = computed(() =>
    [...new Set(this.models().flatMap((model) => model.capabilities))].sort(),
  );
  protected readonly visibleModels = computed(() =>
    filterModels(this.models(), this.search(), this.capability()),
  );
  private readonly priceFormatter = computed(() =>
    new Intl.NumberFormat(this.language() === 'fa' ? 'fa-IR' : 'en-US', {
      style: 'currency',
      currency: 'USD',
      minimumFractionDigits: 2,
      maximumFractionDigits: 8,
    }),
  );

  constructor() {
    effect(() => {
      const language = this.language();
      this.document.documentElement.lang = language;
      this.document.documentElement.dir = language === 'fa' ? 'rtl' : 'ltr';
      this.document.title = this.copy().title + ' | Kelid';
      try {
        this.document.defaultView?.sessionStorage.setItem('kelid.language', language);
      } catch {
        // Language selection is still available when storage is disabled.
      }
    });
  }

  protected retry(): void {
    this.reloadCount.update((count) => count + 1);
  }

  protected formatPrice(amount: number): string {
    return this.priceFormatter().format(amount);
  }

  private savedLanguage(): CatalogLanguage {
    try {
      return this.document.defaultView?.sessionStorage.getItem('kelid.language') === 'fa' ? 'fa' : 'en';
    } catch {
      return 'en';
    }
  }
}

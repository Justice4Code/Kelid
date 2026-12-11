export interface CheckoutOperationsSummary {
  verifiedTopUps: number;
  pendingTopUps: number;
  pendingExchangeRate: number;
  fulfilledTopUps: number;
  receivedIrr: string;
  postedCreditUsd: number;
  netFundingUsd: number;
}

export interface FulfilledTopUp {
  id: string;
  paymentReference: string;
  receivedIrr: string;
  creditUsd: number;
  funding: {
    netFundingUsd: number;
    confirmedBy: string;
    confirmedAtUtc: string;
    fundingSource: 'manual' | 'openrouter';
    upstreamAvailableUsd: number | null;
  };
}

export const operationsCopy = {
  en: {
    title: 'Checkout operations',
    refresh: 'Refresh operations',
    queue: 'Pending fulfillment',
    completed: 'Fulfilled top-ups',
    verified: 'Verified top-ups',
    pending: 'Pending top-ups',
    awaitingRate: 'Awaiting rate',
    fulfilled: 'Fulfilled top-ups',
    received: 'Payments received (IRR)',
    posted: 'Wallet credit posted (USD)',
    funded: 'Upstream credit committed (USD)',
    reference: 'Payment reference',
    verifiedAt: 'Verified',
    creditedAt: 'Fulfilled',
    operator: 'Confirmed by',
    automaticFunding: 'Fulfilled from existing OpenRouter credits',
    availableAtConfirmation: 'OpenRouter balance checked (USD)',
    credit: 'Wallet credit',
    netFunding: 'Net upstream funding (USD)',
    fundingHint: 'Enter the USD amount you already funded upstream.',
    confirm: 'Confirm funding and credit wallet',
    noPending: 'No verified payments are waiting for fulfillment.',
    noCompleted: 'No top-ups have been fulfilled yet.',
    morePending: 'Load more pending payments',
    moreCompleted: 'Load more fulfilled payments',
    invalidFunding: 'Enter a positive USD amount with up to eight decimal places.',
    fundingConfirmed: 'Funding confirmed and wallet credited.',
    fundingConflict: 'The invoice changed or was fulfilled with a different funding amount. Refresh the queue.',
    rateUnavailable: 'Checkout or the required Nobitex rate is temporarily unavailable. Try again.',
    loadFailed: 'Checkout operations could not be loaded. Try again.',
    confirmFailed: 'Funding confirmation could not be saved. Check the queue before retrying.',
    working: 'Working…',
  },
  fa: {
    title: 'عملیات پرداخت',
    refresh: 'به‌روزرسانی عملیات',
    queue: 'شارژهای در انتظار تکمیل',
    completed: 'شارژهای تکمیل‌شده',
    verified: 'شارژهای تأییدشده',
    pending: 'شارژهای در انتظار',
    awaitingRate: 'در انتظار نرخ ارز',
    fulfilled: 'شارژهای تکمیل‌شده',
    received: 'مبالغ دریافتی (ریال)',
    posted: 'اعتبار افزوده‌شده به کیف پول (دلار)',
    funded: 'اعتبار اختصاص‌یافته به ارائه‌دهنده (دلار)',
    reference: 'شماره پیگیری پرداخت',
    verifiedAt: 'زمان تأیید',
    creditedAt: 'زمان تکمیل',
    operator: 'تأییدکننده',
    automaticFunding: 'تکمیل با اعتبار موجود در OpenRouter',
    availableAtConfirmation: 'موجودی بررسی‌شدهٔ OpenRouter (دلار)',
    credit: 'اعتبار کیف پول',
    netFunding: 'خالص اعتبار تأمین‌شده برای ارائه‌دهنده (دلار)',
    fundingHint: 'مبلغ دلاری را که قبلاً برای ارائه‌دهنده تأمین کرده‌اید وارد کنید.',
    confirm: 'تأیید تأمین اعتبار و شارژ کیف پول',
    noPending: 'هیچ پرداخت تأییدشده‌ای در انتظار تکمیل نیست.',
    noCompleted: 'هنوز هیچ شارژی تکمیل نشده است.',
    morePending: 'نمایش پرداخت‌های در انتظار بیشتر',
    moreCompleted: 'نمایش پرداخت‌های تکمیل‌شده بیشتر',
    invalidFunding: 'مبلغ دلاری مثبت با حداکثر هشت رقم اعشار وارد کنید.',
    fundingConfirmed: 'تأمین اعتبار تأیید و کیف پول شارژ شد.',
    fundingConflict: 'فاکتور تغییر کرده یا با مبلغ دیگری تکمیل شده است. صف را به‌روزرسانی کنید.',
    rateUnavailable: 'پرداخت یا نرخ لازم از نوبیتکس موقتاً در دسترس نیست. دوباره تلاش کنید.',
    loadFailed: 'دریافت اطلاعات عملیات انجام نشد. دوباره تلاش کنید.',
    confirmFailed: 'ثبت تأیید تأمین اعتبار انجام نشد. پیش از تلاش دوباره صف را بررسی کنید.',
    working: 'در حال انجام…',
  },
} as const;

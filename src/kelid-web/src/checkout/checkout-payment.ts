import type { TopUpQuote } from './top-up-quote';

export type InvoiceStatus =
  | 'awaitingGateway'
  | 'awaitingPayment'
  | 'expired'
  | 'pendingExchangeRate'
  | 'pendingFulfillment'
  | 'fulfilled';

export type PaymentOutcome =
  | 'paymentNotCompleted'
  | 'paymentNotConfirmed'
  | 'verificationUnavailable'
  | 'reconciliationRequired';

export interface CheckoutInvoice {
  id: string;
  quote: TopUpQuote & { quotedAtUtc: string };
  status: InvoiceStatus;
  paymentUrl: string | null;
  paymentReference: string | null;
  receivedIrr: number | null;
  verifiedAtUtc: string | null;
  creditUsd: number | null;
  recalculationPrice: { irrPerUsdc: number; tomanPerUsdc: number; tradedAtUtc: string } | null;
}

export function isPaymentOutcome(value: string | null): value is PaymentOutcome {
  return value === 'paymentNotCompleted' || value === 'paymentNotConfirmed' ||
    value === 'verificationUnavailable' || value === 'reconciliationRequired';
}

export const checkoutCopy = {
  en: {
    signIn: 'Sign in to pay',
    signOut: 'Sign out of Kelid',
    createPayment: 'Create invoice',
    submitPayment: 'Continue to ZarinPal',
    checkPayment: 'Check payment',
    refresh: 'Refresh',
    operationPending: 'Working…',
    balance: 'Wallet balance',
    paymentStatus: 'Payment status',
    amountDue: 'Invoice amount (IRR)',
    amountDueToman: 'Invoice amount (toman)',
    credit: 'Wallet credit',
    reference: 'Payment reference',
    recalculation: 'Your payment was verified after the invoice expired. We recalculated the USD credit at the Nobitex USDC price.',
    marketRate: 'Nobitex rate (IRR per USDC)',
    marketRateToman: 'Nobitex rate (toman per USDC)',
    expiresAt: 'Invoice expires',
    recent: 'Top-ups',
    more: 'Load more top-ups',
    awaitingGateway: 'Waiting for ZarinPal',
    awaitingPayment: 'Awaiting payment',
    expired: 'Invoice expired',
    pendingExchangeRate: 'Payment verified. Waiting for the exchange rate.',
    pendingFulfillment: 'Payment verified. Waiting for funding confirmation.',
    fulfilled: 'Credited to wallet',
    paymentNotCompleted: 'ZarinPal returned without a completed payment.',
    paymentNotConfirmed: 'ZarinPal has not confirmed the payment.',
    verificationUnavailable: 'Payment verification is temporarily unavailable. Check again in a moment.',
    reconciliationRequired: 'Your payment needs a review. Keep the ZarinPal receipt.',
    signInFailed: 'Sign-in failed. Try again.',
    signInExpired: 'Your session expired. Sign in again to continue.',
    requestFailed: 'Checkout details could not be loaded. Try again.',
    invoiceConflict: 'This checkout expired or changed. Create a new invoice to continue.',
  },
  fa: {
    signIn: 'ورود برای پرداخت',
    signOut: 'خروج از کلید',
    createPayment: 'ایجاد فاکتور',
    submitPayment: 'ادامه در زرین‌پال',
    checkPayment: 'بررسی پرداخت',
    refresh: 'به‌روزرسانی',
    operationPending: 'در حال انجام…',
    balance: 'موجودی کیف پول',
    paymentStatus: 'وضعیت پرداخت',
    amountDue: 'مبلغ فاکتور (ریال)',
    amountDueToman: 'مبلغ فاکتور (تومان)',
    credit: 'اعتبار کیف پول',
    reference: 'شماره پیگیری پرداخت',
    recalculation: 'پرداخت پس از انقضای فاکتور تأیید شد. اعتبار دلاری با قیمت USDC در نوبیتکس دوباره محاسبه شد.',
    marketRate: 'نرخ نوبیتکس (ریال به ازای هر USDC)',
    marketRateToman: 'نرخ نوبیتکس (تومان به ازای هر USDC)',
    expiresAt: 'انقضای فاکتور',
    recent: 'شارژهای کیف پول',
    more: 'نمایش شارژهای بیشتر',
    awaitingGateway: 'در انتظار زرین‌پال',
    awaitingPayment: 'در انتظار پرداخت',
    expired: 'فاکتور منقضی شده است',
    pendingExchangeRate: 'پرداخت تأیید شد. در انتظار نرخ ارز.',
    pendingFulfillment: 'پرداخت تأیید شد. در انتظار تأیید تأمین اعتبار.',
    fulfilled: 'به کیف پول اضافه شد',
    paymentNotCompleted: 'زرین‌پال بدون تکمیل پرداخت به سایت برگشت.',
    paymentNotConfirmed: 'زرین‌پال پرداخت را تأیید نکرده است.',
    verificationUnavailable: 'بررسی پرداخت موقتاً در دسترس نیست. کمی بعد دوباره تلاش کنید.',
    reconciliationRequired: 'پرداخت شما نیاز به بررسی دارد. رسید زرین‌پال را نگه دارید.',
    signInFailed: 'ورود انجام نشد. دوباره تلاش کنید.',
    signInExpired: 'نشست شما منقضی شد. برای ادامه دوباره وارد شوید.',
    requestFailed: 'دریافت اطلاعات پرداخت انجام نشد. دوباره تلاش کنید.',
    invoiceConflict: 'مهلت فاکتور گذشته یا اطلاعات آن تغییر کرده است. برای ادامه فاکتور جدید بسازید.',
  },
} as const;

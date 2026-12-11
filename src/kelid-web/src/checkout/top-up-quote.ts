import type { CatalogLanguage } from '../catalog/catalog';

export type CheckoutDisplayCurrency = 'irr' | 'toman';

export interface TopUpQuote {
  amountUsd: number;
  amountIrr: number;
  amountToman: number;
  irrPerUsd: number;
  tomanPerUsd: number;
  expiresAtUtc: string;
}

export const topUpCopy = {
  en: {
    title: 'Estimate a wallet top-up',
    description: 'Check the cost at the current Nobitex USDC rate.',
    amount: 'Top-up amount (USD)',
    currency: 'Display currency',
    irr: 'Iranian rial (IRR)',
    toman: 'Toman',
    submit: 'Get estimate',
    loading: 'Calculating…',
    invalid: 'Enter at least 5 USD with up to two decimal places.',
    amountOutOfRange: 'The amount is too large. Enter a smaller amount.',
    rateUnavailable: 'The current Nobitex exchange rate is unavailable. Try again later.',
    requestFailed: 'The estimate could not be loaded. Try again.',
    walletAmount: 'Top-up amount',
    amountIrr: 'Estimated cost (IRR)',
    amountToman: 'Estimated cost (toman)',
    rate: 'Rials per USDC',
    tomanRate: 'Tomans per USDC',
    expiresAt: 'Estimate expires',
  },
  fa: {
    title: 'برآورد شارژ کیف پول',
    description: 'هزینهٔ شارژ را با نرخ فعلی USDC نوبیتکس ببینید.',
    amount: 'مبلغ شارژ (دلار آمریکا)',
    currency: 'واحد نمایش',
    irr: 'ریال ایران',
    toman: 'تومان',
    submit: 'محاسبهٔ برآورد',
    loading: 'در حال محاسبه…',
    invalid: 'مبلغی دست‌کم ۵ دلار و با حداکثر دو رقم اعشار وارد کنید.',
    amountOutOfRange: 'این مبلغ بیش از حد بزرگ است. مبلغ کمتری وارد کنید.',
    rateUnavailable: 'فعلاً نرخ جدید نوبیتکس در دسترس نیست. بعداً دوباره تلاش کنید.',
    requestFailed: 'دریافت برآورد انجام نشد. دوباره تلاش کنید.',
    walletAmount: 'مبلغ شارژ',
    amountIrr: 'هزینهٔ برآوردی (ریال)',
    amountToman: 'هزینهٔ برآوردی (تومان)',
    rate: 'ریال به ازای هر USDC',
    tomanRate: 'تومان به ازای هر USDC',
    expiresAt: 'زمان انقضای برآورد',
  },
} satisfies Record<CatalogLanguage, Record<string, string>>;

export function normalizeDecimalInput(input: string): string {
  return input.trim()
    .replace(/[۰-۹]/g, (digit) => String(digit.charCodeAt(0) - 0x06f0))
    .replace(/[٠-٩]/g, (digit) => String(digit.charCodeAt(0) - 0x0660))
    .replace('٫', '.');
}

export function parseTopUpAmount(input: string): string | null {
  const amount = normalizeDecimalInput(input);
  return /^\d+(?:\.\d{1,2})?$/.test(amount) && Number(amount) >= 5 ? amount : null;
}

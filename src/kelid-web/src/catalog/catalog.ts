export type CatalogLanguage = 'en' | 'fa';

export interface CatalogRate {
  unit: string;
  priceUsdIncludingTax: number;
}

export interface CatalogModel {
  id: string;
  name: string;
  capabilities: string[];
  rates: CatalogRate[];
}

export interface CatalogResponse {
  currency: 'USD';
  models: CatalogModel[];
}

interface CatalogCopy {
  title: string;
  priceNote: string;
  search: string;
  capability: string;
  allCapabilities: string;
  loading: string;
  unavailable: string;
  retry: string;
  empty: string;
  noMatches: string;
  capabilities: Readonly<Record<string, string>>;
  units: Readonly<Record<string, string>>;
}

export const catalogCopy: Record<CatalogLanguage, CatalogCopy> = {
  en: {
    title: 'AI model catalog',
    priceNote: 'Prices are in US dollars per billing unit and include tax.',
    search: 'Search by model name or ID',
    capability: 'Capability',
    allCapabilities: 'All capabilities',
    loading: 'Loading models…',
    unavailable: 'The catalog could not be loaded.',
    retry: 'Try again',
    empty: 'No models are published yet.',
    noMatches: 'No models match your filters.',
    capabilities: {
      text: 'Text',
      streaming: 'Streaming',
      image: 'Image',
      audio: 'Audio',
      speech: 'Speech',
      transcription: 'Transcription',
      video: 'Video',
      embeddings: 'Embeddings',
      reranking: 'Reranking',
    },
    units: {
      millionInputTokens: 'Million input tokens',
      millionInputCharacters: 'Million input characters',
      millionOutputTokens: 'Million output tokens',
      image: 'Image',
      audioSecond: 'Second of audio',
      videoSecond: 'Second of video',
      request: 'Request',
    },
  },
  fa: {
    title: 'کاتالوگ مدل‌های هوش مصنوعی',
    priceNote: 'قیمت هر واحد مصرف به دلار آمریکا و با احتساب مالیات است.',
    search: 'جست‌وجو بر اساس نام یا شناسهٔ مدل',
    capability: 'قابلیت',
    allCapabilities: 'همهٔ قابلیت‌ها',
    loading: 'در حال بارگیری مدل‌ها…',
    unavailable: 'بارگیری کاتالوگ انجام نشد.',
    retry: 'تلاش دوباره',
    empty: 'هنوز مدلی منتشر نشده است.',
    noMatches: 'مدلی مطابق فیلترهای شما پیدا نشد.',
    capabilities: {
      text: 'متن',
      streaming: 'پخش جریانی',
      image: 'تصویر',
      audio: 'صوت',
      speech: 'گفتار',
      transcription: 'پیاده‌سازی گفتار',
      video: 'ویدئو',
      embeddings: 'بردارهای معنایی',
      reranking: 'رتبه‌بندی مجدد',
    },
    units: {
      millionInputTokens: 'میلیون توکن ورودی',
      millionInputCharacters: 'میلیون نویسهٔ ورودی',
      millionOutputTokens: 'میلیون توکن خروجی',
      image: 'تصویر',
      audioSecond: 'ثانیهٔ صوت',
      videoSecond: 'ثانیهٔ ویدئو',
      request: 'درخواست',
    },
  },
};

export function filterModels(models: CatalogModel[], query: string, capability: string): CatalogModel[] {
  // Common Arabic and Persian letter variants should match in a model name.
  const normalize = (value: string) => value.trim().toLowerCase().replaceAll('ي', 'ی').replaceAll('ك', 'ک');
  const term = normalize(query);
  return models.filter((model) =>
    (!capability || model.capabilities.includes(capability)) &&
    (normalize(model.name).includes(term) || normalize(model.id).includes(term)));
}

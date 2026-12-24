import { accountResponse } from '../identity/identityApi.ts';
import type { AccountRequest } from '../identity/accountRequest.ts';
import {
  encodeSegment,
  invalidResponse,
  readCatalogJson,
} from './propertyApi.ts';

export type PricingUnit = 'MeterReading' | 'PerMonth' | 'PerPersonPerMonth';

export type BillingServiceType = {
  readonly id: string;
  readonly name: string;
  readonly meterUnit: string | null;
};

// Dates are calendar days in Vietnam, as yyyy-mm-dd. The end day is not included.
export type ServicePrice = {
  readonly serviceTypeId: string;
  readonly pricingUnit: PricingUnit;
  readonly unitPrice: number;
  readonly effectiveFrom: string;
  readonly effectiveTo: string | null;
};

export type ServicePriceGroup = {
  readonly serviceTypeId: string;
  readonly current: ServicePrice | null;
  readonly upcoming: readonly ServicePrice[];
  readonly past: readonly ServicePrice[];
};

const pricingUnits = new Set<unknown>([
  'MeterReading',
  'PerMonth',
  'PerPersonPerMonth',
]);
const isDay = (value: unknown): value is string =>
  typeof value === 'string' && /^\d{4}-\d{2}-\d{2}$/.test(value);
const isText = (value: unknown): value is string =>
  typeof value === 'string' && value.trim().length > 0;

function parseServiceType(value: unknown): BillingServiceType {
  const row = (value ?? {}) as Partial<Record<string, unknown>>;
  if (
    !isText(row.id) ||
    !isText(row.name) ||
    (row.meterUnit !== null && !isText(row.meterUnit))
  )
    invalidResponse();
  return { id: row.id, name: row.name, meterUnit: row.meterUnit };
}

function parsePrice(value: unknown): ServicePrice {
  const row = (value ?? {}) as Partial<Record<string, unknown>>;
  if (
    !isText(row.serviceTypeId) ||
    !pricingUnits.has(row.pricingUnit) ||
    typeof row.unitPrice !== 'number' ||
    !(row.unitPrice > 0) ||
    !isDay(row.effectiveFrom) ||
    (row.effectiveTo !== null && !isDay(row.effectiveTo))
  )
    invalidResponse();
  return {
    serviceTypeId: row.serviceTypeId,
    pricingUnit: row.pricingUnit as PricingUnit,
    unitPrice: row.unitPrice,
    effectiveFrom: row.effectiveFrom,
    effectiveTo: row.effectiveTo,
  };
}

export async function getBillingServiceTypes(
  signal: AbortSignal,
  fetcher: typeof fetch,
): Promise<readonly BillingServiceType[]> {
  const raw = await readCatalogJson(
    '/api/catalog/billing-service-types',
    signal,
    fetcher,
  );
  if (!Array.isArray(raw)) invalidResponse();
  return raw.map(parseServiceType);
}

const pricesPath = (propertyId: string) =>
  `/api/properties/${encodeSegment(propertyId)}/service-prices`;

export async function listServicePrices(
  request: AccountRequest,
  propertyId: string,
  signal: AbortSignal,
): Promise<readonly ServicePrice[]> {
  const raw = await accountResponse<unknown>(
    await request(pricesPath(propertyId), { signal }),
  );
  if (!Array.isArray(raw)) invalidResponse();
  return raw.map(parsePrice);
}

export async function publishServicePrice(
  request: AccountRequest,
  propertyId: string,
  price: Omit<ServicePrice, 'effectiveTo'>,
  closePreviousPrice: boolean,
): Promise<void> {
  const { serviceTypeId, pricingUnit, unitPrice, effectiveFrom } = price;
  await accountResponse<unknown>(
    await request(`${pricesPath(propertyId)}/${encodeSegment(serviceTypeId)}`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({
        pricingUnit,
        unitPrice,
        effectiveFrom,
        closePreviousPrice,
      }),
    }),
  );
}

export async function endServicePrice(
  request: AccountRequest,
  propertyId: string,
  serviceTypeId: string,
  effectiveTo: string,
): Promise<void> {
  await accountResponse<unknown>(
    await request(
      `${pricesPath(propertyId)}/${encodeSegment(serviceTypeId)}/end`,
      {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ effectiveTo }),
      },
    ),
  );
}

// The server accepts a new price or an end only on the first day of the next
// month in Vietnam, which is seven hours ahead of UTC all year.
export function vietnamDays(now: number) {
  const local = new Date(now + 7 * 3_600_000);
  const next = new Date(
    Date.UTC(local.getUTCFullYear(), local.getUTCMonth() + 1, 1),
  );
  return {
    today: local.toISOString().slice(0, 10),
    nextMonth: next.toISOString().slice(0, 10),
  };
}

export const isEffectiveOn = (price: ServicePrice, day: string) =>
  price.effectiveFrom <= day &&
  (price.effectiveTo === null || day < price.effectiveTo);

export function groupServicePrices(
  prices: readonly ServicePrice[],
  today: string,
): readonly ServicePriceGroup[] {
  return [...new Set(prices.map((price) => price.serviceTypeId))].map((id) => {
    const own = prices
      .filter((price) => price.serviceTypeId === id)
      .sort((a, b) => a.effectiveFrom.localeCompare(b.effectiveFrom));
    return {
      serviceTypeId: id,
      current: own.find((price) => isEffectiveOn(price, today)) ?? null,
      upcoming: own.filter((price) => price.effectiveFrom > today),
      past: own
        .filter(
          ({ effectiveTo }) => effectiveTo !== null && effectiveTo <= today,
        )
        .reverse(),
    };
  });
}

// Vietnamese notation: a dot groups thousands and a comma starts the decimals.
// "4.000" is four thousand, so a number field cannot be used here.
export function parseUnitPrice(text: string): number | null {
  const compact = text.replace(/\s/g, '');
  if (!/^(?:\d{1,12}|\d{1,3}(?:\.\d{3}){1,3})(?:,\d{1,2})?$/.test(compact))
    return null;
  const value = Number(compact.replaceAll('.', '').replace(',', '.'));
  return value > 0 ? value : null;
}

export const formatUnitPrice = (value: number) =>
  `${new Intl.NumberFormat('vi-VN', { maximumFractionDigits: 2 }).format(value)} ₫`;

export function pricingUnitLabel(unit: PricingUnit, meterUnit: string | null) {
  if (unit === 'PerMonth') return 'mỗi tháng';
  if (unit === 'PerPersonPerMonth') return 'mỗi người mỗi tháng';
  if (meterUnit === null) return 'theo chỉ số đồng hồ';
  return `mỗi ${meterUnit === 'm3' ? 'm³' : meterUnit}, theo đồng hồ`;
}

export const formatDay = (day: string) => day.split('-').reverse().join('/');

// The last day a price still applies, given the first day it does not.
export const lastDay = (end: string) =>
  formatDay(
    new Date(Date.parse(`${end}T00:00:00Z`) - 86_400_000)
      .toISOString()
      .slice(0, 10),
  );

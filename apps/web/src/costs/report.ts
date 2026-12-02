/**
 * Pure helpers for the cost report page: building-local date ranges kept in
 * the URL, client-side range checks that mirror the API, and number formatting.
 * The API stays the source of truth and answers 422 on anything it rejects.
 */

import type { MeterCost, PeriodCost } from '@/api/types'

/** Same limit as `CostEndpoints.MaxDays`. */
export const MAX_REPORT_DAYS = 92
const MIN_DATE = '2000-01-01'
const MAX_DATE = '2100-12-31'
const DATE_PATTERN = /^\d{4}-\d{2}-\d{2}$/

export interface DateRange {
  from: string
  to: string
}

export type RangeErrors = Partial<Record<keyof DateRange, string>>

/** Day number of a YYYY-MM-DD calendar date, or null when it is not a real date. */
function dayNumber(value: string): number | null {
  if (!DATE_PATTERN.test(value)) {
    return null
  }
  const [year, month, day] = value.split('-').map(Number)
  const time = Date.UTC(year, month - 1, day)
  const back = new Date(time)
  if (back.getUTCFullYear() !== year || back.getUTCMonth() !== month - 1 || back.getUTCDate() !== day) {
    return null
  }
  return time / 86_400_000
}

function fromDayNumber(day: number): string {
  return new Date(day * 86_400_000).toISOString().slice(0, 10)
}

/** True for a real calendar date YYYY-MM-DD in the range the API accepts. */
export function isLocalDate(value: unknown): value is string {
  return typeof value === 'string' && dayNumber(value) !== null && value >= MIN_DATE && value <= MAX_DATE
}

/** Shifts a local date by whole days. */
export function addDays(date: string, days: number): string {
  const day = dayNumber(date)
  if (day === null) {
    throw new RangeError(`Not a date: ${date}`)
  }
  return fromDayNumber(day + days)
}

/** Number of local dates in the range, both ends included. */
export function daysInRange(range: DateRange): number {
  const from = dayNumber(range.from)
  const to = dayNumber(range.to)
  return from === null || to === null ? 0 : to - from + 1
}

/** Today's date on the building's wall clock (not the browser's). */
export function localToday(timeZone: string, now: Date = new Date()): string {
  // en-CA formats as YYYY-MM-DD.
  return new Intl.DateTimeFormat('en-CA', {
    timeZone,
    year: 'numeric',
    month: '2-digit',
    day: '2-digit',
  }).format(now)
}

/** Month to date at the building: the first of its current month through today. */
export function monthToDate(today: string): DateRange {
  return { from: `${today.slice(0, 8)}01`, to: today }
}

export interface RangePreset {
  label: string
  range: DateRange
}

/** Ranges offered as one-click links, all relative to the building's today. */
export function presets(today: string): RangePreset[] {
  const firstOfMonth = `${today.slice(0, 8)}01`
  const lastMonthEnd = addDays(firstOfMonth, -1)
  return [
    { label: 'Month to date', range: monthToDate(today) },
    { label: 'Last month', range: { from: `${lastMonthEnd.slice(0, 8)}01`, to: lastMonthEnd } },
    { label: 'Last 7 days', range: { from: addDays(today, -6), to: today } },
    { label: 'Last 30 days', range: { from: addDays(today, -29), to: today } },
  ]
}

/** Problems the API would report for this range, keyed like its field errors. */
export function rangeErrors(range: DateRange): RangeErrors {
  const errors: RangeErrors = {}
  for (const field of ['from', 'to'] as const) {
    if (!range[field]) {
      errors[field] = `${field === 'from' ? 'From' : 'To'} is required.`
    } else if (!isLocalDate(range[field])) {
      errors[field] = `Use a date between ${MIN_DATE} and ${MAX_DATE}.`
    }
  }
  if (!errors.from && !errors.to) {
    if (range.to < range.from) {
      errors.to = 'To must be on or after from.'
    } else if (daysInRange(range) > MAX_REPORT_DAYS) {
      errors.to = `A report covers at most ${MAX_REPORT_DAYS} days.`
    }
  }
  return errors
}

/**
 * The range in the URL query when it is a valid one, otherwise the fallback.
 * A hand-edited or stale link therefore still opens a report.
 */
export function rangeFromQuery(query: Record<string, unknown>, fallback: DateRange): DateRange {
  const first = (value: unknown): unknown => (Array.isArray(value) ? value[0] : value)
  const range = { from: first(query.from), to: first(query.to) }
  return isLocalDate(range.from) && isLocalDate(range.to) && Object.keys(rangeErrors(range as DateRange)).length === 0
    ? (range as DateRange)
    : fallback
}

/** `part` as a share of `whole` in percent, or null when there is nothing to share. */
export function share(part: number, whole: number): number | null {
  return whole > 0 ? (part / whole) * 100 : null
}

/** Stored readings against the readings a meter's interval allows in the window, 0–100 %. */
export function coverage(meter: Pick<MeterCost, 'readings' | 'expectedReadings'>): number | null {
  return meter.expectedReadings > 0 ? Math.min(100, (meter.readings / meter.expectedReadings) * 100) : null
}

/** Periods with the most expensive first; ties by name so the order is stable. */
export function sortPeriods(periods: PeriodCost[]): PeriodCost[] {
  return [...periods].sort(
    (a, b) =>
      b.cost - a.cost ||
      a.tariffName.localeCompare(b.tariffName) ||
      a.period.localeCompare(b.period) ||
      a.ratePerKwh - b.ratePerKwh,
  )
}

/** Minor-unit digits per currency; same table as `TariffRules.Currencies`. */
export const CURRENCY_DIGITS: Readonly<Record<string, number>> = {
  AUD: 2,
  BRL: 2,
  CAD: 2,
  CHF: 2,
  COP: 2,
  EUR: 2,
  GBP: 2,
  JPY: 0,
  MXN: 2,
  USD: 2,
}

/** An amount the API already rounded, shown with exactly the currency's minor-unit digits. */
export function formatMoney(amount: number, currency: string, locale?: string): string {
  const digits = CURRENCY_DIGITS[currency] ?? 2
  return new Intl.NumberFormat(locale, {
    style: 'currency',
    currency,
    minimumFractionDigits: digits,
    maximumFractionDigits: digits,
  }).format(amount)
}

/**
 * A price per kWh. Tariff rates have up to six decimals (the API's limit);
 * trailing zeros are dropped. Pass fewer `maxDigits` for derived averages.
 */
export function formatRate(rate: number, currency: string, locale?: string, maxDigits = 6): string {
  const digits = CURRENCY_DIGITS[currency] ?? 2
  const amount = new Intl.NumberFormat(locale, {
    style: 'currency',
    currency,
    minimumFractionDigits: digits,
    maximumFractionDigits: Math.max(digits, maxDigits),
  }).format(rate)
  return `${amount}/kWh`
}

export function formatKwh(value: number, locale?: string): string {
  return `${value.toLocaleString(locale, { minimumFractionDigits: 3, maximumFractionDigits: 3 })} kWh`
}

export function formatPercent(value: number | null, locale?: string): string {
  return value === null ? '—' : `${value.toLocaleString(locale, { maximumFractionDigits: 1 })} %`
}

/** A local date as the building's weekday and date, e.g. "Mon 15 Jun 2026". */
export function formatLocalDate(date: string, locale?: string): string {
  const day = dayNumber(date)
  if (day === null) {
    return date
  }
  // The date is already local to the building; format it in UTC so it does not shift.
  return new Intl.DateTimeFormat(locale, {
    timeZone: 'UTC',
    weekday: 'short',
    day: 'numeric',
    month: 'short',
    year: 'numeric',
  }).format(new Date(day * 86_400_000))
}

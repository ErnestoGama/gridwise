import { describe, expect, it } from 'vitest'

import type { PeriodCost } from '@/api/types'

import {
  addDays,
  coverage,
  daysInRange,
  formatLocalDate,
  formatMoney,
  formatRate,
  isLocalDate,
  localToday,
  monthToDate,
  presets,
  rangeErrors,
  rangeFromQuery,
  share,
  sortPeriods,
} from './report'

describe('local dates', () => {
  it('accepts only real calendar dates inside the API range', () => {
    expect(isLocalDate('2026-02-28')).toBe(true)
    expect(isLocalDate('2028-02-29')).toBe(true)
    expect(isLocalDate('2026-02-29')).toBe(false)
    expect(isLocalDate('2026-13-01')).toBe(false)
    expect(isLocalDate('2026-6-1')).toBe(false)
    expect(isLocalDate('1999-12-31')).toBe(false)
    expect(isLocalDate('2101-01-01')).toBe(false)
    expect(isLocalDate(undefined)).toBe(false)
  })

  it('adds days across month and year ends and counts both ends of a range', () => {
    expect(addDays('2026-03-01', -1)).toBe('2026-02-28')
    expect(addDays('2026-12-31', 1)).toBe('2027-01-01')
    expect(daysInRange({ from: '2026-06-15', to: '2026-06-16' })).toBe(2)
    expect(daysInRange({ from: '2026-01-01', to: '2026-04-02' })).toBe(92)
  })

  it("takes today from the building's clock, not the browser's", () => {
    // 23:30 UTC on 31 March is already 1 April in Madrid and still 31 March in Bogotá.
    const now = new Date('2026-03-31T23:30:00Z')

    expect(localToday('Europe/Madrid', now)).toBe('2026-04-01')
    expect(localToday('America/Bogota', now)).toBe('2026-03-31')
  })

  it('offers month to date, last month and rolling ranges relative to today', () => {
    expect(monthToDate('2026-03-05')).toEqual({ from: '2026-03-01', to: '2026-03-05' })
    expect(presets('2026-03-05').map((p) => [p.label, p.range.from, p.range.to])).toEqual([
      ['Month to date', '2026-03-01', '2026-03-05'],
      ['Last month', '2026-02-01', '2026-02-28'],
      ['Last 7 days', '2026-02-27', '2026-03-05'],
      ['Last 30 days', '2026-02-04', '2026-03-05'],
    ])
    expect(presets('2026-01-10')[1].range).toEqual({ from: '2025-12-01', to: '2025-12-31' })
  })

  it('formats a local date without shifting it into the browser time zone', () => {
    expect(formatLocalDate('2026-06-15', 'en-GB')).toBe('Mon, 15 Jun 2026')
    expect(formatLocalDate('nonsense', 'en-GB')).toBe('nonsense')
  })
})

describe('rangeErrors', () => {
  it('mirrors the API rules field by field', () => {
    expect(rangeErrors({ from: '2026-06-15', to: '2026-06-16' })).toEqual({})
    expect(rangeErrors({ from: '', to: '2026-06-16' })).toEqual({ from: 'From is required.' })
    expect(rangeErrors({ from: '2026-02-30', to: '' })).toEqual({
      from: 'Use a date between 2000-01-01 and 2100-12-31.',
      to: 'To is required.',
    })
    expect(rangeErrors({ from: '2026-06-16', to: '2026-06-15' })).toEqual({ to: 'To must be on or after from.' })
  })

  it('allows exactly 92 days and refuses 93', () => {
    expect(rangeErrors({ from: '2026-01-01', to: '2026-04-02' })).toEqual({})
    expect(rangeErrors({ from: '2026-01-01', to: '2026-04-03' })).toEqual({ to: 'A report covers at most 92 days.' })
  })
})

describe('rangeFromQuery', () => {
  const fallback = { from: '2026-06-01', to: '2026-06-10' }

  it('uses a valid range from the URL', () => {
    expect(rangeFromQuery({ from: '2026-05-01', to: '2026-05-31' }, fallback)).toEqual({
      from: '2026-05-01',
      to: '2026-05-31',
    })
    expect(rangeFromQuery({ from: ['2026-05-01', 'x'], to: '2026-05-02' }, fallback)).toEqual({
      from: '2026-05-01',
      to: '2026-05-02',
    })
  })

  it('falls back for missing, malformed, reversed or too long ranges', () => {
    expect(rangeFromQuery({}, fallback)).toBe(fallback)
    expect(rangeFromQuery({ from: '2026-05-01' }, fallback)).toBe(fallback)
    expect(rangeFromQuery({ from: 'yesterday', to: '2026-05-02' }, fallback)).toBe(fallback)
    expect(rangeFromQuery({ from: '2026-05-02', to: '2026-05-01' }, fallback)).toBe(fallback)
    expect(rangeFromQuery({ from: '2026-01-01', to: '2026-12-31' }, fallback)).toBe(fallback)
  })
})

describe('shares and coverage', () => {
  it('returns null instead of dividing by zero', () => {
    expect(share(1, 4)).toBe(25)
    expect(share(0, 0)).toBeNull()
    expect(coverage({ readings: 48, expectedReadings: 96 })).toBe(50)
    expect(coverage({ readings: 0, expectedReadings: 0 })).toBeNull()
  })

  it('caps coverage at 100 % when a meter sent more readings than its interval allows', () => {
    expect(coverage({ readings: 100, expectedReadings: 96 })).toBe(100)
  })
})

describe('sortPeriods', () => {
  const period = (name: string, cost: number, rate = 0.1): PeriodCost => ({
    tariffId: 't',
    tariffName: 'Harbor Hall',
    period: name,
    ratePerKwh: rate,
    energyKwh: 1,
    cost,
    readings: 1,
  })

  it('puts the most expensive period first and breaks ties by name and rate', () => {
    const sorted = sortPeriods([period('valley', 0.2), period('peak', 0.5), period('shoulder', 0.2, 0.2), period('shoulder', 0.2)])

    expect(sorted.map((p) => `${p.period}@${p.ratePerKwh}`)).toEqual([
      'peak@0.1',
      'shoulder@0.1',
      'shoulder@0.2',
      'valley@0.1',
    ])
  })
})

describe('money', () => {
  it("shows the currency's minor-unit digits", () => {
    expect(formatMoney(1.02, 'EUR', 'en-GB')).toBe('€1.02')
    expect(formatMoney(1, 'EUR', 'en-GB')).toBe('€1.00')
    expect(formatMoney(1234, 'JPY', 'en-GB')).toBe('JP¥1,234')
    // Intl puts a no-break space between the code and the amount.
    expect(formatMoney(15000.5, 'COP', 'en-GB').replace(/\s/g, ' ')).toBe('COP 15,000.50')
  })

  it('shows rates with up to six decimals', () => {
    expect(formatRate(0.2135, 'EUR', 'en-GB')).toBe('€0.2135/kWh')
    expect(formatRate(0.1, 'EUR', 'en-GB')).toBe('€0.10/kWh')
    expect(formatRate(0.000001, 'EUR', 'en-GB')).toBe('€0.000001/kWh')
    expect(formatRate(63.29 / 403.2, 'EUR', 'en-GB', 4)).toBe('€0.157/kWh')
  })
})

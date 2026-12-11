import { describe, expect, it } from 'vitest'

import type { PeriodComparison, ScenarioVersion } from '@/api/types'

import {
  apiFieldErrors,
  changePercent,
  describeChange,
  differenceSummary,
  draftErrors,
  draftFromVersion,
  emptyChange,
  emptyDraft,
  errorsForChange,
  formatDays,
  formatShift,
  formatSignedKwh,
  formatSignedMoney,
  normalizeNote,
  overlaps,
  parseTime,
  quarterHours,
  sortPeriodComparisons,
  toContent,
  versionFromQuery,
  type ScenarioDraft,
} from './editor'

function draft(overrides: Partial<ScenarioDraft> = {}): ScenarioDraft {
  return { ...emptyDraft({ from: '2026-06-01', to: '2026-06-30' }), name: 'Evening shift', ...overrides }
}

describe('parseTime', () => {
  it('reads quarter hours and allows 24:00 only as an end', () => {
    expect(parseTime('00:00', false)).toBe(0)
    expect(parseTime('17:45', false)).toBe(1065)
    expect(parseTime('24:00', true)).toBe(1440)
    expect(parseTime('24:00', false)).toBeNull()
    expect(parseTime('17:10', false)).toBeNull()
    expect(parseTime('7:00', false)).toBeNull()
    expect(parseTime('25:00', true)).toBeNull()
  })

  it('offers the same choices the API accepts', () => {
    const starts = quarterHours('start')
    const ends = quarterHours('end')
    expect(starts).toHaveLength(96)
    expect(starts[0]).toBe('00:00')
    expect(starts.at(-1)).toBe('23:45')
    expect(ends[0]).toBe('00:15')
    expect(ends.at(-1)).toBe('24:00')
  })
})

describe('draftErrors', () => {
  it('accepts the default draft', () => {
    expect(draftErrors(draft(), true)).toEqual({})
  })

  it('requires a name only for new scenarios', () => {
    expect(draftErrors(draft({ name: '  ' }), true)).toEqual({ name: 'Name is required.' })
    expect(draftErrors(draft({ name: '' }), false)).toEqual({})
    expect(draftErrors(draft({ name: 'x'.repeat(121) }), true).name).toBe('Name must be at most 120 characters.')
    expect(draftErrors(draft({ name: 'a\u0007b' }), true).name).toBe('Name must not contain control characters.')
  })

  it('checks the period like the API', () => {
    expect(draftErrors(draft({ from: '' }), false)).toEqual({ from: 'From is required.' })
    expect(draftErrors(draft({ to: '2026-02-30' }), false).to).toMatch(/^Use a local date/)
    expect(draftErrors(draft({ to: '2026-05-31' }), false)).toEqual({ to: 'To must be on or after from.' })
    // 1 June – 31 August is 92 days; one more is refused.
    expect(draftErrors(draft({ to: '2026-08-31' }), false)).toEqual({})
    expect(draftErrors(draft({ to: '2026-09-01' }), false)).toEqual({ to: 'A scenario covers at most 92 days.' })
  })

  it('needs one to ten changes', () => {
    expect(draftErrors(draft({ changes: [] }), false)).toEqual({ changes: 'Add at least one schedule change.' })
    const many = Array.from({ length: 11 }, () => ({ ...emptyChange(), days: ['sun' as const] }))
    expect(draftErrors(draft({ changes: many }), false)).toEqual({ changes: 'A scenario has at most 10 changes.' })
  })

  it('keys change problems like the API (changes[i].field)', () => {
    const errors = draftErrors(
      draft({
        changes: [
          emptyChange(),
          { kind: 'reduce_load', days: [], start: '10:00', end: '09:00', percent: '0', shiftMinutes: '' },
        ],
      }),
      false,
    )
    expect(errors).toEqual({
      'changes[1].days': 'Days must list at least one of mon, tue, wed, thu, fri, sat, sun, each once.',
      'changes[1].end': 'End must be after start.',
      'changes[1].percent': 'Percent must be a whole number from 1 to 100.',
    })
  })

  it('checks shifts: non-zero quarter hours inside the same day', () => {
    const shift = (shiftMinutes: string, start = '17:00', end = '20:00') =>
      draftErrors(draft({ changes: [{ ...emptyChange(), start, end, shiftMinutes }] }), false)['changes[0].shiftMinutes']
    expect(shift('-180')).toBeUndefined()
    expect(shift('0')).toMatch(/non-zero multiple of 15/)
    expect(shift('20')).toMatch(/non-zero multiple of 15/)
    expect(shift('')).toMatch(/non-zero multiple of 15/)
    expect(shift('1.5')).toMatch(/non-zero multiple of 15/)
    expect(shift('240')).toBeUndefined()
    expect(shift('255')).toBe('The shifted window must stay within the same day (00:00–24:00).')
    expect(shift('-1020')).toBeUndefined()
    expect(shift('-1035')).toBe('The shifted window must stay within the same day (00:00–24:00).')
    expect(shift('240', '17:00', '24:00')).toMatch(/same day/)
  })

  it('ignores the shift field when reducing load', () => {
    const errors = draftErrors(draft({ changes: [{ ...emptyChange(), kind: 'reduce_load', shiftMinutes: 'abc' }] }), false)
    expect(errors).toEqual({})
  })

  it('reports overlapping windows on a shared day on the later change', () => {
    const changes = [
      { ...emptyChange(), days: ['mon' as const, 'tue' as const], start: '17:00', end: '20:00' },
      { ...emptyChange(), kind: 'reduce_load' as const, days: ['tue' as const], start: '19:45', end: '22:00' },
      { ...emptyChange(), days: ['wed' as const], start: '17:00', end: '20:00' },
    ]
    expect(overlaps(changes)).toEqual([[0, 1]])
    expect(draftErrors(draft({ changes }), false)).toEqual({
      'changes[1]': 'This change overlaps change 1: windows on the same day must not overlap.',
    })
    // Touching windows (end is exclusive) do not overlap.
    expect(overlaps([changes[0], { ...changes[1], start: '20:00' }])).toEqual([])
  })

  it('checks the note after trimming', () => {
    expect(normalizeNote('  \r\n ')).toBeNull()
    expect(normalizeNote(' a\r\nb\rc ')).toBe('a\nb\nc')
    expect(draftErrors(draft({ note: 'x'.repeat(501) }), false).note).toBe('Note must be at most 500 characters.')
    expect(draftErrors(draft({ note: `  ${'x'.repeat(500)}  ` }), false)).toEqual({})
    expect(draftErrors(draft({ note: 'line\n\tindented' }), false)).toEqual({})
    expect(draftErrors(draft({ note: 'bell\u0007' }), false).note).toBe('Note must not contain control characters.')
  })
})

describe('toContent and drafts from versions', () => {
  const version: ScenarioVersion = {
    version: 2,
    from: '2026-06-01',
    to: '2026-06-14',
    note: 'Night cleaning',
    contentDigest: 'ab'.repeat(32),
    createdBy: { id: 'u1', displayName: 'Ana' },
    createdAt: '2026-06-15T10:00:00Z',
    changes: [
      { kind: 'shift_load', days: ['mon', 'fri'], start: '17:00', end: '19:00', percent: 40, shiftMinutes: -120 },
      { kind: 'reduce_load', days: ['sat'], start: '00:00', end: '24:00', percent: 10, shiftMinutes: null },
    ],
  }

  it('round-trips a stored version through the form', () => {
    const d = draftFromVersion(version)
    expect(d.changes[1].shiftMinutes).toBe('')
    expect(toContent(d)).toEqual({
      from: version.from,
      to: version.to,
      note: version.note,
      changes: version.changes,
    })
  })

  it('sends days in week order, numbers as numbers and no shift for reductions', () => {
    const content = toContent(
      draft({
        note: '  ',
        changes: [{ kind: 'reduce_load', days: ['sun', 'mon'], start: '01:00', end: '02:00', percent: ' 25 ', shiftMinutes: '30' }],
      }),
    )
    expect(content.note).toBeNull()
    expect(content.changes).toEqual([
      { kind: 'reduce_load', days: ['mon', 'sun'], start: '01:00', end: '02:00', percent: 25, shiftMinutes: null },
    ])
  })
})

describe('API field errors', () => {
  it('takes the first message per field and splits them per change', () => {
    const errors = apiFieldErrors({
      to: ['A scenario covers at most 92 days.', 'ignored'],
      'changes[0].start': ['Start must be a time HH:mm on a quarter hour, 00:00–23:45.'],
      'changes[1]': ['This change overlaps change 1: windows on the same day must not overlap.'],
      'changes[10].percent': ['Percent is required.'],
      empty: [],
    })
    expect(errors.to).toBe('A scenario covers at most 92 days.')
    expect(errors.empty).toBeUndefined()
    expect(errorsForChange(errors, 0)).toEqual({ start: 'Start must be a time HH:mm on a quarter hour, 00:00–23:45.' })
    expect(errorsForChange(errors, 1)).toEqual({ '': 'This change overlaps change 1: windows on the same day must not overlap.' })
    expect(errorsForChange(errors, 10)).toEqual({ percent: 'Percent is required.' })
  })
})

describe('wording', () => {
  it('writes days as ranges of three or more', () => {
    expect(formatDays(['mon', 'tue', 'wed', 'thu', 'fri'])).toBe('Mon–Fri')
    expect(formatDays(['sat', 'sun'])).toBe('Sat, Sun')
    expect(formatDays(['sun', 'mon', 'wed', 'thu', 'fri'])).toBe('Mon, Wed–Fri, Sun')
    expect(formatDays(['mon', 'tue', 'wed', 'thu', 'fri', 'sat', 'sun'])).toBe('Every day')
  })

  it('describes shifts and reductions', () => {
    expect(formatShift(-180)).toBe('3 h earlier')
    expect(formatShift(45)).toBe('45 min later')
    expect(formatShift(-90)).toBe('1 h 30 min earlier')
    expect(describeChange({ kind: 'shift_load', days: ['mon', 'tue', 'wed', 'thu', 'fri'], start: '17:00', end: '20:00', percent: 50, shiftMinutes: -180 })).toBe(
      'Move 50 % of the load on Mon–Fri 17:00–20:00 3 h earlier (to 14:00–17:00)',
    )
    expect(describeChange({ kind: 'reduce_load', days: ['sat', 'sun'], start: '00:00', end: '24:00', percent: 20, shiftMinutes: null })).toBe(
      'Reduce the load on Sat, Sun 00:00–24:00 by 20 %',
    )
  })

  it('signs differences and summarises them', () => {
    expect(formatSignedMoney(-0.67, 'EUR', 'en-US')).toBe('−€0.67')
    expect(formatSignedMoney(1, 'JPY', 'en-US')).toBe('+¥1')
    expect(formatSignedMoney(0, 'EUR', 'en-US')).toBe('€0.00')
    expect(formatSignedKwh(-1.5, 'en-US')).toBe('−1.500 kWh')
    expect(changePercent(0, 5)).toBeNull()
    expect(changePercent(2.16, 1.49)).toBeCloseTo(-31.02, 2)

    const baseline = { energyKwh: 10, pricedEnergyKwh: 10, unpricedEnergyKwh: 0, cost: 2.16 }
    expect(differenceSummary(baseline, { cost: -0.67 }, 'EUR', 'en-US')).toBe(
      'The scenario would have cost €0.67 less (31 % of the measured cost).',
    )
    expect(differenceSummary(baseline, { cost: 0.2 }, 'EUR', 'en-US')).toMatch(/^The scenario would have cost €0.20 more/)
    expect(differenceSummary(baseline, { cost: 0 }, 'EUR')).toBe('The scenario costs the same as the measured schedule.')
    expect(differenceSummary({ ...baseline, cost: 0 }, { cost: 1 }, 'EUR', 'en-US')).toBe('The scenario would have cost €1.00 more.')
    expect(differenceSummary(baseline, { cost: 0 }, null)).toMatch(/No tariff is assigned/)
  })

  it('orders periods by the size of their cost change', () => {
    const p = (period: string, baselineCost: number, scenarioCost: number): PeriodComparison => ({
      tariffId: 't',
      tariffName: 'Standard',
      period,
      ratePerKwh: 0.2,
      baselineEnergyKwh: 0,
      scenarioEnergyKwh: 0,
      baselineCost,
      scenarioCost,
    })
    const sorted = sortPeriodComparisons([p('Off-peak', 1, 1.3), p('Shoulder', 1, 1), p('Peak', 2, 1)])
    expect(sorted.map((x) => x.period)).toEqual(['Peak', 'Off-peak', 'Shoulder'])
  })
})

describe('versionFromQuery', () => {
  it('shows a stored version or falls back to the latest', () => {
    expect(versionFromQuery('2', [3, 2, 1], 3)).toBe(2)
    expect(versionFromQuery(['1'], [3, 2, 1], 3)).toBe(1)
    expect(versionFromQuery('9', [3, 2, 1], 3)).toBe(3)
    expect(versionFromQuery('2.5', [3, 2, 1], 3)).toBe(3)
    expect(versionFromQuery(undefined, [1], 1)).toBe(1)
  })
})

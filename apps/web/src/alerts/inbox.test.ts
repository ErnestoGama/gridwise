import { describe, expect, it } from 'vitest'

import type { AlertHistoryEntry } from '@/api/types'
import {
  apiFilters,
  coverageText,
  durationText,
  formatUtc,
  historyText,
  inboxQueryFrom,
  inboxQueryTo,
  localWindow,
  noteError,
  normalizeNote,
  offsetText,
  ratioText,
  statusText,
} from './inbox'

const BUILDING = '0b6f2a52-1c3d-4e5f-8a9b-0c1d2e3f4a5b'

describe('inbox filters in the URL', () => {
  it('defaults to open alerts and drops unknown values', () => {
    expect(inboxQueryFrom({})).toEqual({ status: 'open', severity: null, kind: null, buildingId: null })
    expect(
      inboxQueryFrom({ status: 'closed', severity: 'urgent', kind: ['overnight_load'], buildingId: 'nope' }),
    ).toEqual({ status: 'open', severity: null, kind: null, buildingId: null })
  })

  it('reads valid filters and lower-cases the building id', () => {
    expect(
      inboxQueryFrom({ status: 'all', severity: 'high', kind: 'overnight_load', buildingId: BUILDING.toUpperCase() }),
    ).toEqual({ status: 'all', severity: 'high', kind: 'overnight_load', buildingId: BUILDING })
  })

  it('round-trips and leaves defaults out of the query', () => {
    const filters = inboxQueryFrom({ status: 'resolved', kind: 'high_consumption', buildingId: BUILDING })
    expect(inboxQueryTo(filters)).toEqual({ status: 'resolved', kind: 'high_consumption', buildingId: BUILDING })
    expect(inboxQueryFrom(inboxQueryTo(filters))).toEqual(filters)
    expect(inboxQueryTo(inboxQueryFrom({}))).toEqual({})
  })

  it('sends no status to the API for "all"', () => {
    expect(apiFilters(inboxQueryFrom({ status: 'all' }))).toEqual({
      status: undefined,
      severity: undefined,
      kind: undefined,
      buildingId: undefined,
    })
    expect(apiFilters(inboxQueryFrom({ severity: 'low' }))).toMatchObject({ status: 'open', severity: 'low' })
  })
})

describe('alert text', () => {
  it('names the resolution of resolved alerts only', () => {
    expect(statusText('open', null)).toBe('Open')
    expect(statusText('resolved', 'expected_usage')).toBe('Resolved — expected usage')
    expect(statusText('resolved', 'superseded')).toBe('Resolved — replaced by a newer evaluation')
  })

  it('gives the ratio to expected, or nothing when nothing was expected', () => {
    expect(ratioText(12, 5)).toBe('2.4× expected')
    expect(ratioText(10, 3)).toBe('3.33× expected')
    expect(ratioText(4, 0)).toBeNull()
  })

  it('formats instants in UTC and durations in hours and minutes', () => {
    expect(formatUtc('2026-12-04T09:15:30+01:00')).toBe('2026-12-04 08:15 UTC')
    expect(formatUtc('not a date')).toBe('not a date')
    expect(durationText('2026-12-04T01:00:00Z', '2026-12-04T01:45:00Z')).toBe('45 min')
    expect(durationText('2026-12-04T01:00:00Z', '2026-12-04T03:00:00Z')).toBe('2 h')
    expect(durationText('2026-12-04T01:00:00Z', '2026-12-04T03:15:00Z')).toBe('2 h 15 min')
  })

  it('shows the building wall clock as sent, with 24:00 for runs cut at midnight', () => {
    expect(
      localWindow({ localDate: '2026-03-29', localStartsAt: '2026-03-29T01:30:00+01:00', localEndsAt: '2026-03-29T03:30:00+02:00' }),
    ).toBe('01:30–03:30')
    expect(
      localWindow({ localDate: '2026-12-03', localStartsAt: '2026-12-03T22:00:00-05:00', localEndsAt: '2026-12-04T00:00:00-05:00' }),
    ).toBe('22:00–24:00')
    expect(offsetText('2026-12-03T22:00:00-05:00')).toBe('UTC-05:00')
    expect(offsetText('2026-12-03T22:00:00+00:00')).toBe('UTC')
    expect(offsetText('2026-12-03T22:00:00Z')).toBe('UTC')
  })

  it('says how much of the day could be judged', () => {
    const evaluation = {
      id: 'e',
      expectedReadings: 96,
      comparedReadings: 90,
      unknownReadings: 0,
      excludedReadings: 0,
      dayStart: '',
      dayEnd: '',
      evaluatedAt: '',
    }
    expect(coverageText(evaluation)).toBe('90 of 96 readings compared')
    expect(coverageText({ ...evaluation, unknownReadings: 4, excludedReadings: 2 })).toBe(
      '90 of 96 readings compared, 4 without a usual value, 2 excluded as spikes',
    )
  })

  it('describes each history step, with GridWise for the worker', () => {
    const entry = (patch: Partial<AlertHistoryEntry>): AlertHistoryEntry => ({
      version: 1,
      type: 'raised',
      resolution: null,
      actor: null,
      note: null,
      occurredAt: '2026-12-04T08:00:00Z',
      ...patch,
    })
    const ana = { id: 'u', displayName: 'Ana Ops' }
    expect(historyText(entry({}))).toBe('Raised by GridWise')
    expect(historyText(entry({ type: 'acknowledged', actor: ana }))).toBe('Acknowledged by Ana Ops')
    expect(historyText(entry({ type: 'resolved', actor: ana, resolution: 'action_taken' }))).toBe(
      'Resolved by Ana Ops — action taken',
    )
    expect(historyText(entry({ type: 'superseded' }))).toContain('newer evaluation')
  })
})

describe('notes', () => {
  it('trims and stores line breaks as \\n, like the API', () => {
    expect(normalizeNote('   ')).toBeNull()
    expect(normalizeNote('  Fan left on\r\nSwitched off\r  ')).toBe('Fan left on\nSwitched off')
  })

  it('requires a note only for resolving', () => {
    expect(noteError('', false)).toBeUndefined()
    expect(noteError(' \n ', true)).toMatch(/Say what was done/)
    expect(noteError('Checked the chiller', true)).toBeUndefined()
  })

  it('counts the stored note against the 500-character limit', () => {
    expect(noteError(`  ${'a'.repeat(500)}  `, true)).toBeUndefined()
    expect(noteError('a'.repeat(501), true)).toMatch(/500 characters \(it has 501\)/)
    // CRLF is stored as one character.
    expect(noteError(`${'a'.repeat(249)}\r\n${'b'.repeat(250)}`, true)).toBeUndefined()
  })

  it('refuses control characters other than line breaks and tabs', () => {
    expect(noteError('ok\tfine\nnext line', true)).toBeUndefined()
    expect(noteError('bell\u0007', true)).toMatch(/control characters/)
    expect(noteError('c1\u0090', true)).toMatch(/control characters/)
  })
})

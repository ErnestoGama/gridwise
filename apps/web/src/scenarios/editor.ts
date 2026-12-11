/**
 * Pure helpers for the scenario pages: an editable draft of a version, client
 * checks that mirror `ScenarioInput`/`ScenarioRules` in the API (same field
 * keys and messages, so API 422s land on the same inputs), the request body,
 * and wording for changes and differences. The API stays the authority.
 */

import type { FieldErrors } from '@/api/client'
import type { ScenarioContent } from '@/api/scenarios'
import {
  SCENARIO_KINDS,
  WEEKDAYS,
  type ComparisonTotals,
  type PeriodComparison,
  type ScenarioChange,
  type ScenarioKind,
  type ScenarioVersion,
  type Weekday,
} from '@/api/types'
import { daysInRange, formatKwh, formatMoney, isLocalDate } from '@/costs/report'

/** Same limits as `ScenarioRules`. */
export const NAME_MAX_LENGTH = 120
export const NOTE_MAX_LENGTH = 500
export const MAX_CHANGES = 10
export const MAX_SCENARIO_DAYS = 92
const SLOT_MINUTES = 15
const MINUTES_PER_DAY = 1440

/** A change as typed in the form: numbers stay text until they are checked. */
export interface ChangeDraft {
  kind: ScenarioKind
  days: Weekday[]
  start: string
  end: string
  percent: string
  shiftMinutes: string
}

export interface ScenarioDraft {
  name: string
  from: string
  to: string
  note: string
  changes: ChangeDraft[]
}

/** Problems keyed like the API's field errors: `name`, `from`, `changes[1].start`, … */
export type DraftErrors = Record<string, string>

export const KIND_LABELS: Readonly<Record<ScenarioKind, string>> = {
  shift_load: 'Move load',
  reduce_load: 'Reduce load',
}

export const DAY_LABELS: Readonly<Record<Weekday, string>> = {
  mon: 'Mon',
  tue: 'Tue',
  wed: 'Wed',
  thu: 'Thu',
  fri: 'Fri',
  sat: 'Sat',
  sun: 'Sun',
}

/** A starting point most buildings can try: move half of the weekday evening peak three hours earlier. */
export function emptyChange(): ChangeDraft {
  return {
    kind: 'shift_load',
    days: ['mon', 'tue', 'wed', 'thu', 'fri'],
    start: '17:00',
    end: '20:00',
    percent: '50',
    shiftMinutes: '-180',
  }
}

export function emptyDraft(period: { from: string; to: string }): ScenarioDraft {
  return { name: '', ...period, note: '', changes: [emptyChange()] }
}

/** The form prefilled with a stored version, to save a new version from it. */
export function draftFromVersion(version: ScenarioVersion, name = ''): ScenarioDraft {
  return {
    name,
    from: version.from,
    to: version.to,
    note: version.note ?? '',
    changes: version.changes.map((c) => ({
      kind: c.kind,
      days: [...c.days],
      start: c.start,
      end: c.end,
      percent: String(c.percent),
      shiftMinutes: c.shiftMinutes === null ? '' : String(c.shiftMinutes),
    })),
  }
}

/** Minutes after midnight for `HH:mm` on a quarter hour; `24:00` only as an end. Same as `TariffRules.ParseTime`. */
export function parseTime(value: string, allowEndOfDay: boolean): number | null {
  const match = /^(\d{2}):(\d{2})$/.exec(value)
  if (!match) {
    return null
  }
  const hours = Number(match[1])
  const minutes = Number(match[2])
  if (hours === 24 && minutes === 0) {
    return allowEndOfDay ? MINUTES_PER_DAY : null
  }
  return hours > 23 || minutes > 59 || minutes % SLOT_MINUTES !== 0 ? null : hours * 60 + minutes
}

export function formatTime(minutes: number): string {
  const h = Math.floor(minutes / 60)
  const m = minutes % 60
  return `${String(h).padStart(2, '0')}:${String(m).padStart(2, '0')}`
}

/** Quarter hours offered in the time selects: starts 00:00–23:45, ends 00:15–24:00. */
export function quarterHours(kind: 'start' | 'end'): string[] {
  const first = kind === 'start' ? 0 : SLOT_MINUTES
  const last = kind === 'start' ? MINUTES_PER_DAY - SLOT_MINUTES : MINUTES_PER_DAY
  const times: string[] = []
  for (let m = first; m <= last; m += SLOT_MINUTES) {
    times.push(formatTime(m))
  }
  return times
}

/** A whole number written in plain digits (optional minus), or null. */
function readInteger(value: string): number | null {
  const text = value.trim()
  return /^-?\d{1,6}$/.test(text) ? Number(text) : null
}

// Same classes as .NET char.IsControl.
const CONTROL = /[\u0000-\u001f\u007f-\u009f]/
const CONTROL_EXCEPT_NEWLINE_TAB = /[\u0000-\u0008\u000b-\u001f\u007f-\u009f]/

/** The note as the API stores it: trimmed, `\n` line endings, null when empty. */
export function normalizeNote(note: string): string | null {
  const trimmed = note.trim()
  return trimmed === '' ? null : trimmed.replace(/\r\n|\r/g, '\n')
}

function changeErrors(change: ChangeDraft, prefix: string, errors: DraftErrors): boolean {
  const problems: Record<string, string> = {}
  if (!SCENARIO_KINDS.includes(change.kind)) {
    problems.kind = `Kind must be one of: ${SCENARIO_KINDS.join(', ')}.`
  }
  if (change.days.length === 0 || new Set(change.days).size !== change.days.length) {
    problems.days = 'Days must list at least one of mon, tue, wed, thu, fri, sat, sun, each once.'
  }
  const start = parseTime(change.start, false)
  const end = parseTime(change.end, true)
  if (start === null) {
    problems.start = 'Start must be a time HH:mm on a quarter hour, 00:00–23:45.'
  }
  if (end === null) {
    problems.end = 'End must be a time HH:mm on a quarter hour, 00:15–24:00.'
  }
  if (start !== null && end !== null && end <= start) {
    problems.end = 'End must be after start.'
  }
  const percent = readInteger(change.percent)
  if (change.percent.trim() === '') {
    problems.percent = 'Percent is required.'
  } else if (percent === null || percent < 1 || percent > 100) {
    problems.percent = 'Percent must be a whole number from 1 to 100.'
  }
  if (change.kind === 'shift_load') {
    const shift = readInteger(change.shiftMinutes)
    if (shift === null || shift === 0 || shift % SLOT_MINUTES !== 0) {
      problems.shiftMinutes = 'Shift minutes must be a non-zero multiple of 15 (negative moves load earlier).'
    } else if (start !== null && end !== null && (start + shift < 0 || end + shift > MINUTES_PER_DAY)) {
      problems.shiftMinutes = 'The shifted window must stay within the same day (00:00–24:00).'
    }
  }
  for (const [field, message] of Object.entries(problems)) {
    errors[`${prefix}.${field}`] = message
  }
  return Object.keys(problems).length === 0
}

/** Index pairs of changes whose windows share a day and a quarter hour (`ScenarioRules.Overlaps`). */
export function overlaps(changes: Pick<ScenarioChange, 'days' | 'start' | 'end'>[]): [number, number][] {
  const pairs: [number, number][] = []
  for (let i = 0; i < changes.length; i++) {
    for (let j = i + 1; j < changes.length; j++) {
      const a = changes[i]
      const b = changes[j]
      const sharesDay = a.days.some((d) => b.days.includes(d))
      const [as, ae, bs, be] = [
        parseTime(a.start, false),
        parseTime(a.end, true),
        parseTime(b.start, false),
        parseTime(b.end, true),
      ]
      if (sharesDay && as !== null && ae !== null && bs !== null && be !== null && as < be && bs < ae) {
        pairs.push([i, j])
      }
    }
  }
  return pairs
}

/** Everything the API would refuse in this draft; `requireName` for a new scenario. */
export function draftErrors(draft: ScenarioDraft, requireName: boolean): DraftErrors {
  const errors: DraftErrors = {}
  if (requireName) {
    const name = draft.name.trim()
    if (name === '') {
      errors.name = 'Name is required.'
    } else if (name.length > NAME_MAX_LENGTH) {
      errors.name = `Name must be at most ${NAME_MAX_LENGTH} characters.`
    } else if (CONTROL.test(name)) {
      errors.name = 'Name must not contain control characters.'
    }
  }

  for (const field of ['from', 'to'] as const) {
    if (!draft[field]) {
      errors[field] = `${field === 'from' ? 'From' : 'To'} is required.`
    } else if (!isLocalDate(draft[field])) {
      errors[field] = 'Use a local date YYYY-MM-DD between 2000-01-01 and 2100-12-31.'
    }
  }
  if (!errors.from && !errors.to) {
    if (draft.to < draft.from) {
      errors.to = 'To must be on or after from.'
    } else if (daysInRange(draft) > MAX_SCENARIO_DAYS) {
      errors.to = `A scenario covers at most ${MAX_SCENARIO_DAYS} days.`
    }
  }

  if (draft.changes.length === 0) {
    errors.changes = 'Add at least one schedule change.'
  } else if (draft.changes.length > MAX_CHANGES) {
    errors.changes = `A scenario has at most ${MAX_CHANGES} changes.`
  } else {
    let valid = true
    draft.changes.forEach((change, i) => {
      valid = changeErrors(change, `changes[${i}]`, errors) && valid
    })
    if (valid) {
      for (const [a, b] of overlaps(draft.changes)) {
        errors[`changes[${b}]`] = `This change overlaps change ${a + 1}: windows on the same day must not overlap.`
      }
    }
  }

  const note = normalizeNote(draft.note)
  if (note !== null) {
    if (note.length > NOTE_MAX_LENGTH) {
      errors.note = `Note must be at most ${NOTE_MAX_LENGTH} characters.`
    } else if (CONTROL_EXCEPT_NEWLINE_TAB.test(note)) {
      errors.note = 'Note must not contain control characters.'
    }
  }
  return errors
}

/** Request body for a draft that passed `draftErrors`. Days are sent in week order. */
export function toContent(draft: ScenarioDraft): ScenarioContent {
  return {
    from: draft.from,
    to: draft.to,
    note: normalizeNote(draft.note),
    changes: draft.changes.map((c) => ({
      kind: c.kind,
      days: WEEKDAYS.filter((d) => c.days.includes(d)),
      start: c.start,
      end: c.end,
      percent: Number(c.percent.trim()),
      shiftMinutes: c.kind === 'shift_load' ? Number(c.shiftMinutes.trim()) : null,
    })),
  }
}

/** First message per field of an API 422, in the same shape as `draftErrors`. */
export function apiFieldErrors(fields: FieldErrors): DraftErrors {
  const errors: DraftErrors = {}
  for (const [field, messages] of Object.entries(fields)) {
    if (messages[0]) {
      errors[field] = messages[0]
    }
  }
  return errors
}

/** Errors for one change, by field (`''` for the change as a whole, e.g. an overlap). */
export function errorsForChange(errors: DraftErrors, index: number): Record<string, string> {
  const prefix = `changes[${index}]`
  const own: Record<string, string> = {}
  for (const [key, message] of Object.entries(errors)) {
    if (key === prefix) {
      own[''] = message
    } else if (key.startsWith(`${prefix}.`)) {
      own[key.slice(prefix.length + 1)] = message
    }
  }
  return own
}

/** Days in week order; three or more consecutive days become a range ("Mon–Fri, Sun"). */
export function formatDays(days: readonly Weekday[]): string {
  const indexes = WEEKDAYS.map((d, i) => (days.includes(d) ? i : -1)).filter((i) => i >= 0)
  if (indexes.length === 7) {
    return 'Every day'
  }
  const parts: string[] = []
  let i = 0
  while (i < indexes.length) {
    let j = i
    while (j + 1 < indexes.length && indexes[j + 1] === indexes[j] + 1) {
      j++
    }
    const first = DAY_LABELS[WEEKDAYS[indexes[i]]]
    const last = DAY_LABELS[WEEKDAYS[indexes[j]]]
    if (j - i >= 2) {
      parts.push(`${first}–${last}`)
    } else {
      for (let k = i; k <= j; k++) {
        parts.push(DAY_LABELS[WEEKDAYS[indexes[k]]])
      }
    }
    i = j + 1
  }
  return parts.join(', ')
}

/** "3 h earlier", "45 min later", "1 h 30 min earlier". */
export function formatShift(minutes: number): string {
  const size = Math.abs(minutes)
  const h = Math.floor(size / 60)
  const m = size % 60
  const amount = [h > 0 ? `${h} h` : '', m > 0 ? `${m} min` : ''].filter(Boolean).join(' ')
  return `${amount} ${minutes < 0 ? 'earlier' : 'later'}`
}

/** One change in plain words, e.g. "Move 50 % of the load on Mon–Fri 17:00–20:00 3 h earlier (to 14:00–17:00)". */
export function describeChange(change: ScenarioChange): string {
  const window = `${formatDays(change.days)} ${change.start}–${change.end}`
  if (change.kind === 'reduce_load' || change.shiftMinutes === null) {
    return `Reduce the load on ${window} by ${change.percent} %`
  }
  const start = parseTime(change.start, false)
  const end = parseTime(change.end, true)
  const target =
    start !== null && end !== null
      ? ` (to ${formatTime(start + change.shiftMinutes)}–${formatTime(end + change.shiftMinutes)})`
      : ''
  return `Move ${change.percent} % of the load on ${window} ${formatShift(change.shiftMinutes)}${target}`
}

/** The version shown for `?version=`: a stored version number, otherwise the latest. */
export function versionFromQuery(value: unknown, versions: readonly number[], latest: number): number {
  const text = Array.isArray(value) ? value[0] : value
  if (typeof text === 'string' && /^\d{1,9}$/.test(text)) {
    const n = Number(text)
    if (versions.includes(n)) {
      return n
    }
  }
  return latest
}

/** Scenario minus baseline in percent of the baseline, or null when the baseline is zero. */
export function changePercent(baseline: number, scenario: number): number | null {
  return baseline === 0 ? null : ((scenario - baseline) / baseline) * 100
}

/** An amount with an explicit sign; zero has none. */
export function formatSignedMoney(amount: number, currency: string, locale?: string): string {
  if (amount === 0) {
    return formatMoney(0, currency, locale)
  }
  return `${amount > 0 ? '+' : '−'}${formatMoney(Math.abs(amount), currency, locale)}`
}

export function formatSignedKwh(value: number, locale?: string): string {
  if (value === 0) {
    return formatKwh(0, locale)
  }
  return `${value > 0 ? '+' : '−'}${formatKwh(Math.abs(value), locale)}`
}

/** The headline under the comparison tiles. */
export function differenceSummary(
  baseline: ComparisonTotals,
  difference: { cost: number },
  currency: string | null,
  locale?: string,
): string {
  if (currency === null) {
    return 'No tariff is assigned to this building, so neither side can be priced.'
  }
  if (difference.cost === 0) {
    return 'The scenario costs the same as the measured schedule.'
  }
  const amount = formatMoney(Math.abs(difference.cost), currency, locale)
  const pct = changePercent(baseline.cost, baseline.cost + difference.cost)
  const share =
    pct === null ? '' : ` (${Math.abs(pct).toLocaleString(locale, { maximumFractionDigits: 1 })} % of the measured cost)`
  return difference.cost < 0
    ? `The scenario would have cost ${amount} less${share}.`
    : `The scenario would have cost ${amount} more${share}.`
}

/** Periods with the largest cost change first; ties by name so the order is stable. */
export function sortPeriodComparisons(periods: PeriodComparison[]): PeriodComparison[] {
  const delta = (p: PeriodComparison) => Math.abs(p.scenarioCost - p.baselineCost)
  return [...periods].sort(
    (a, b) =>
      delta(b) - delta(a) ||
      a.tariffName.localeCompare(b.tariffName) ||
      a.period.localeCompare(b.period) ||
      a.ratePerKwh - b.ratePerKwh,
  )
}

/**
 * Pure helpers for the alerts inbox and alert page: filters kept in the URL,
 * labels in plain words, building-local times read from the API's offset
 * strings, and note checks that mirror the API (which stays the source of
 * truth and answers 422 by field on anything it refuses).
 */

import type { AlertFilters } from '@/api/alerts'
import {
  ALERT_KINDS,
  ALERT_NOTE_MAX_LENGTH,
  ALERT_SEVERITIES,
  ALERT_STATUSES,
  type AlertDetail,
  type AlertHistoryEntry,
  type AlertKind,
  type AlertResolution,
  type AlertSeverity,
  type AlertStatus,
} from '@/api/types'

/** Status choice in the URL: one status, or `all`. Without one the inbox shows open alerts. */
export type StatusChoice = AlertStatus | 'all'
export const STATUS_CHOICES: readonly StatusChoice[] = [...ALERT_STATUSES, 'all']
export const DEFAULT_STATUS: StatusChoice = 'open'

export interface InboxQuery {
  status: StatusChoice
  severity: AlertSeverity | null
  kind: AlertKind | null
  buildingId: string | null
}

type QueryValue = string | null | (string | null)[] | undefined
const GUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i

function single(value: QueryValue): string | null {
  return typeof value === 'string' ? value : null
}

function oneOf<T extends string>(value: QueryValue, allowed: readonly T[]): T | null {
  const text = single(value)
  return text !== null && (allowed as readonly string[]).includes(text) ? (text as T) : null
}

/** Reads the inbox filters from the route query; unknown values are dropped. */
export function inboxQueryFrom(query: Record<string, QueryValue>): InboxQuery {
  const building = single(query.buildingId)
  return {
    status: oneOf(query.status, STATUS_CHOICES) ?? DEFAULT_STATUS,
    severity: oneOf(query.severity, ALERT_SEVERITIES),
    kind: oneOf(query.kind, ALERT_KINDS),
    buildingId: building !== null && GUID.test(building) ? building.toLowerCase() : null,
  }
}

/** Route query for the filters; defaults are left out so the plain URL stays short. */
export function inboxQueryTo(filters: InboxQuery): Record<string, string> {
  const query: Record<string, string> = {}
  if (filters.status !== DEFAULT_STATUS) {
    query.status = filters.status
  }
  if (filters.severity) {
    query.severity = filters.severity
  }
  if (filters.kind) {
    query.kind = filters.kind
  }
  if (filters.buildingId) {
    query.buildingId = filters.buildingId
  }
  return query
}

/** Filters to send to the API. */
export function apiFilters(filters: InboxQuery): AlertFilters {
  return {
    status: filters.status === 'all' ? undefined : filters.status,
    severity: filters.severity ?? undefined,
    kind: filters.kind ?? undefined,
    buildingId: filters.buildingId ?? undefined,
  }
}

export const STATUS_LABELS: Record<StatusChoice, string> = {
  open: 'Open',
  acknowledged: 'Acknowledged',
  resolved: 'Resolved',
  all: 'All',
}

export const SEVERITY_LABELS: Record<AlertSeverity, string> = {
  low: 'Low',
  medium: 'Medium',
  high: 'High',
}

export const KIND_LABELS: Record<AlertKind, string> = {
  overnight_load: 'Overnight load',
  high_consumption: 'High consumption',
}

export const RESOLUTION_LABELS: Record<AlertResolution, string> = {
  action_taken: 'Action taken',
  expected_usage: 'Expected usage',
  superseded: 'Replaced by a newer evaluation',
}

/** Status in words, with the resolution once resolved. */
export function statusText(status: AlertStatus, resolution: AlertResolution | null): string {
  return status === 'resolved' && resolution
    ? `Resolved — ${RESOLUTION_LABELS[resolution].toLowerCase()}`
    : STATUS_LABELS[status]
}

const kwhFormat = new Intl.NumberFormat('en', { minimumFractionDigits: 1, maximumFractionDigits: 3 })

export function formatKwh(value: number): string {
  return `${kwhFormat.format(value)} kWh`
}

/** "2.4× expected", or null when nothing was expected. */
export function ratioText(observedKwh: number, expectedKwh: number): string | null {
  if (expectedKwh <= 0) {
    return null
  }
  const ratio = Math.round((observedKwh / expectedKwh) * 100) / 100
  return `${ratio}× expected`
}

/** "2026-12-04 10:15 UTC" — instants in lists are shown in UTC so everyone reads the same text. */
export function formatUtc(instant: string): string {
  const date = new Date(instant)
  if (Number.isNaN(date.getTime())) {
    return instant
  }
  return `${date.toISOString().slice(0, 16).replace('T', ' ')} UTC`
}

/** Minutes between two instants, as "45 min" or "2 h 15 min". */
export function durationText(startsAt: string, endsAt: string): string {
  const minutes = Math.round((Date.parse(endsAt) - Date.parse(startsAt)) / 60_000)
  if (!Number.isFinite(minutes) || minutes < 0) {
    return '—'
  }
  const hours = Math.floor(minutes / 60)
  const rest = minutes % 60
  if (hours === 0) {
    return `${rest} min`
  }
  return rest === 0 ? `${hours} h` : `${hours} h ${rest} min`
}

/** Wall-clock HH:mm of an ISO string with offset, as written by the API (no conversion). */
function wallClock(local: string): string {
  return local.slice(11, 16)
}

/**
 * "02:00–04:30" on the clock that defined the alert's day. A run cut at local
 * midnight ends at 24:00 of its own day, as in the API's explanation.
 */
export function localWindow(alert: Pick<AlertDetail, 'localDate' | 'localStartsAt' | 'localEndsAt'>): string {
  const end = alert.localEndsAt.slice(0, 10) > alert.localDate ? '24:00' : wallClock(alert.localEndsAt)
  return `${wallClock(alert.localStartsAt)}–${end}`
}

/** UTC offset of an ISO string, e.g. "UTC+01:00"; "UTC" for Z or +00:00. */
export function offsetText(local: string): string {
  const match = /([+-]\d{2}:\d{2}|Z)$/.exec(local)
  if (!match || match[1] === 'Z' || match[1] === '+00:00') {
    return 'UTC'
  }
  return `UTC${match[1]}`
}

/** "48 of 96 readings compared" plus what could not be judged. */
export function coverageText(evaluation: AlertDetail['evaluation']): string {
  const parts = [`${evaluation.comparedReadings} of ${evaluation.expectedReadings} readings compared`]
  if (evaluation.unknownReadings > 0) {
    parts.push(`${evaluation.unknownReadings} without a usual value`)
  }
  if (evaluation.excludedReadings > 0) {
    parts.push(`${evaluation.excludedReadings} excluded as spikes`)
  }
  return parts.join(', ')
}

/** One history line in words. */
export function historyText(entry: AlertHistoryEntry): string {
  const who = entry.actor ? entry.actor.displayName : 'GridWise'
  switch (entry.type) {
    case 'raised':
      return 'Raised by GridWise'
    case 'acknowledged':
      return `Acknowledged by ${who}`
    case 'resolved':
      return entry.resolution
        ? `Resolved by ${who} — ${RESOLUTION_LABELS[entry.resolution].toLowerCase()}`
        : `Resolved by ${who}`
    case 'superseded':
      return 'Resolved by GridWise — a newer evaluation of the day replaced this anomaly'
  }
}

// Same line breaks as .NET's ReplaceLineEndings: CRLF, CR, LF, NEL, FF, LS, PS.
const LINE_BREAKS = /\r\n|[\r\n\u0085\u000C\u2028\u2029]/g
// char.IsControl other than line feed and tab.
const CONTROL = /[\u0000-\u0008\u000B-\u001F\u007F-\u009F]/

/** The note as the API stores it: trimmed, line breaks as \n, null when blank. */
export function normalizeNote(value: string): string | null {
  const trimmed = value.trim()
  return trimmed === '' ? null : trimmed.replace(LINE_BREAKS, '\n')
}

/** The API's note rules: required for resolving, at most 500 characters, no control characters. */
export function noteError(value: string, required: boolean): string | undefined {
  const note = normalizeNote(value)
  if (note === null) {
    return required ? 'Say what was done, or why the usage was expected.' : undefined
  }
  if (note.length > ALERT_NOTE_MAX_LENGTH) {
    return `Keep the note to ${ALERT_NOTE_MAX_LENGTH} characters (it has ${note.length}).`
  }
  if (CONTROL.test(note)) {
    return 'Remove the control characters from the note.'
  }
  return undefined
}

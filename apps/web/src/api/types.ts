// Shapes returned by the API (`services/api`); JSON uses camelCase.

export type Role = 'operator' | 'analyst' | 'manager' | 'admin'

export interface Membership {
  organizationId: string
  organizationName: string
  organizationSlug: string
  role: Role
}

export interface Me {
  id: string
  email: string
  displayName: string
  memberships: Membership[]
}

export interface Page<T> {
  items: T[]
  nextCursor: string | null
}

export interface Building {
  id: string
  name: string
  timeZone: string
  floorAreaM2: number | null
  meterCount: number
  createdAt: string
}

export interface Meter {
  id: string
  buildingId: string
  serial: string
  kind: MeterKind
  intervalMinutes: number
  createdAt: string
}

export interface BuildingDetail {
  id: string
  name: string
  timeZone: string
  floorAreaM2: number | null
  createdAt: string
  updatedAt: string
  meters: Meter[]
}

// Mirrors MeterRules in the API; the API stays the source of truth and
// rejects anything else with a field error.
export const METER_KINDS = ['main', 'hvac', 'lighting', 'plug', 'process'] as const
export type MeterKind = (typeof METER_KINDS)[number]
export const METER_INTERVALS = [5, 10, 15, 30, 60] as const
export const DEFAULT_INTERVAL_MINUTES = 15

/** One stored interval. Same shape in the readings response and in live messages. */
export interface LiveReading {
  sequence: number
  readingStart: string
  energyKwh: number
}

export type QualityFlagKind = 'gap' | 'spike'

export interface QualityFlag {
  id: string
  kind: QualityFlagKind
  intervalStart: string
  intervalEnd: string
  missingIntervals: number | null
  sequence: number | null
  observedKwh: number | null
  baselineKwh: number | null
  ruleVersion: number
  flaggedAt: string
  updatedAt: string
}

export interface MeterWindow {
  meterId: string
  serial: string
  kind: MeterKind
  intervalMinutes: number
  readings: LiveReading[]
  qualityFlags: QualityFlag[]
}

export interface BuildingReadings {
  buildingId: string
  from: string
  to: string
  meters: MeterWindow[]
}

/** Pushed by `/hubs/telemetry` after a batch with new readings is committed. */
export interface ReadingsIngestedMessage {
  organizationId: string
  buildingId: string
  batchId: string
  receivedAt: string
  qualityFlagsChanged: boolean
  meters: { meterId: string; readings: LiveReading[] }[]
}

/** Totals of a cost report; costs are already rounded to the currency's minor unit by the API. */
export interface CostTotals {
  energyKwh: number
  pricedEnergyKwh: number
  unpricedEnergyKwh: number
  cost: number
  readings: number
  unpricedReadings: number
}

export interface PeriodCost {
  tariffId: string
  tariffName: string
  period: string
  ratePerKwh: number
  energyKwh: number
  cost: number
  readings: number
}

export interface DayCost {
  /** Building-local date, YYYY-MM-DD. */
  date: string
  energyKwh: number
  cost: number
  unpricedEnergyKwh: number
  readings: number
}

export interface MeterCost {
  meterId: string
  serial: string
  kind: MeterKind
  intervalMinutes: number
  energyKwh: number
  cost: number
  unpricedEnergyKwh: number
  readings: number
  expectedReadings: number
}

/** `GET …/buildings/{id}/costs`: energy priced by the building's tariffs over local dates. */
export interface BuildingCosts {
  buildingId: string
  timeZone: string
  /** Null when no tariff is assigned to the building. */
  currency: string | null
  from: string
  to: string
  windowStart: string
  windowEnd: string
  totals: CostTotals
  periods: PeriodCost[]
  days: DayCost[]
  meters: MeterCost[]
}

// Mirrors AlertRules / AnomalyRules in the API.
export const ALERT_STATUSES = ['open', 'acknowledged', 'resolved'] as const
export type AlertStatus = (typeof ALERT_STATUSES)[number]
export const ALERT_SEVERITIES = ['low', 'medium', 'high'] as const
export type AlertSeverity = (typeof ALERT_SEVERITIES)[number]
export const ALERT_KINDS = ['overnight_load', 'high_consumption'] as const
export type AlertKind = (typeof ALERT_KINDS)[number]
/** Resolutions an operator may choose; `superseded` is set by the worker only. */
export const OPERATOR_RESOLUTIONS = ['action_taken', 'expected_usage'] as const
export type OperatorResolution = (typeof OPERATOR_RESOLUTIONS)[number]
export type AlertResolution = OperatorResolution | 'superseded'
export type AlertAction = 'acknowledge' | 'resolve'
/** Same limit as `AlertRules.NoteMaxLength`. */
export const ALERT_NOTE_MAX_LENGTH = 500

export interface AlertSummary {
  id: string
  status: AlertStatus
  resolution: AlertResolution | null
  kind: AlertKind
  severity: AlertSeverity
  buildingId: string
  buildingName: string
  meterId: string
  meterSerial: string
  /** Building-local date the anomaly belongs to (YYYY-MM-DD). */
  localDate: string
  startsAt: string
  endsAt: string
  observedKwh: number
  expectedKwh: number
  raisedAt: string
  acknowledgedAt: string | null
  resolvedAt: string | null
}

export interface AlertActor {
  id: string
  displayName: string
}

export interface AlertHistoryEntry {
  version: number
  type: 'raised' | 'acknowledged' | 'resolved' | 'superseded'
  resolution: AlertResolution | null
  /** Null for the worker. */
  actor: AlertActor | null
  note: string | null
  occurredAt: string
}

export interface AlertEvaluation {
  id: string
  expectedReadings: number
  comparedReadings: number
  unknownReadings: number
  excludedReadings: number
  dayStart: string
  dayEnd: string
  evaluatedAt: string
}

export interface AlertDetail extends AlertSummary {
  /** Zone of the evaluation that defined the local day. */
  timeZone: string
  /** Wall-clock times in `timeZone`, with their offset (e.g. `2026-11-30T02:00:00+01:00`). */
  localStartsAt: string
  localEndsAt: string
  readingCount: number
  upperKwh: number
  ratioToExpected: number | null
  ruleVersion: number
  anomalyId: string
  detectedAt: string
  anomalySupersededAt: string | null
  evaluation: AlertEvaluation
  replacesAlertId: string | null
  replacedByAlertId: string | null
  explanation: string
  version: number
  acknowledgedBy: AlertActor | null
  resolvedBy: AlertActor | null
  resolutionNote: string | null
  allowedActions: AlertAction[]
  history: AlertHistoryEntry[]
}

// Mirrors ScenarioRules in the API.
export const SCENARIO_KINDS = ['shift_load', 'reduce_load'] as const
export type ScenarioKind = (typeof SCENARIO_KINDS)[number]
export const WEEKDAYS = ['mon', 'tue', 'wed', 'thu', 'fri', 'sat', 'sun'] as const
export type Weekday = (typeof WEEKDAYS)[number]

/** One schedule change as the API stores it: times are `HH:mm` on the building's clock. */
export interface ScenarioChange {
  kind: ScenarioKind
  days: Weekday[]
  start: string
  end: string
  percent: number
  /** Only for `shift_load`; negative moves load earlier. */
  shiftMinutes: number | null
}

export interface ScenarioActor {
  id: string
  displayName: string
}

export interface ScenarioVersion {
  version: number
  from: string
  to: string
  note: string | null
  contentDigest: string
  createdBy: ScenarioActor
  createdAt: string
  changes: ScenarioChange[]
}

export interface ScenarioVersionSummary extends Omit<ScenarioVersion, 'changes'> {
  changeCount: number
}

export interface ScenarioSummary {
  id: string
  name: string
  buildingId: string
  buildingName: string
  latestVersion: number
  createdAt: string
  updatedAt: string
}

export interface ScenarioDetail extends ScenarioSummary {
  timeZone: string
  createdBy: ScenarioActor
  current: ScenarioVersion
  /** Newest first. */
  versions: ScenarioVersionSummary[]
  /** Only on saves: false when the content equalled the latest version and nothing was stored. */
  created?: boolean | null
}

export interface ComparisonTotals {
  energyKwh: number
  pricedEnergyKwh: number
  unpricedEnergyKwh: number
  cost: number
}

export interface PeriodComparison {
  tariffId: string
  tariffName: string
  period: string
  ratePerKwh: number
  baselineEnergyKwh: number
  scenarioEnergyKwh: number
  baselineCost: number
  scenarioCost: number
}

export interface ChangeEffect extends ScenarioChange {
  position: number
  readings: number
  matchedKwh: number
  movedKwh: number
  removedKwh: number
}

/** `GET …/scenarios/{id}/comparison`: measured readings against the scenario, both priced by the building's tariffs. */
export interface ScenarioComparison {
  scenarioId: string
  name: string
  version: number
  contentDigest: string
  buildingId: string
  timeZone: string
  currency: string | null
  from: string
  to: string
  windowStart: string
  windowEnd: string
  measuredReadings: number
  baseline: ComparisonTotals
  scenario: ComparisonTotals
  /** Scenario minus baseline; the cost is rounded from the exact difference. */
  difference: { energyKwh: number; cost: number }
  periods: PeriodComparison[]
  changes: ChangeEffect[]
  assumptions: string[]
}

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

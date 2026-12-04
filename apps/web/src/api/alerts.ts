import { api, postJson } from './client'
import type { AlertDetail, AlertKind, AlertSeverity, AlertStatus, AlertSummary, OperatorResolution, Page } from './types'

const alerts = (organizationId: string) => `/v1/organizations/${encodeURIComponent(organizationId)}/alerts`

export interface AlertFilters {
  status?: AlertStatus
  severity?: AlertSeverity
  kind?: AlertKind
  buildingId?: string
}

/** Alerts newest first (by when they were raised). */
export function listAlerts(
  organizationId: string,
  filters: AlertFilters,
  cursor?: string | null,
): Promise<Page<AlertSummary>> {
  const query = new URLSearchParams({ limit: '25' })
  for (const [name, value] of Object.entries(filters)) {
    if (value) {
      query.set(name, value)
    }
  }
  if (cursor) {
    query.set('cursor', cursor)
  }
  return api<Page<AlertSummary>>(`${alerts(organizationId)}?${query}`)
}

export const getAlert = (organizationId: string, alertId: string) =>
  api<AlertDetail>(`${alerts(organizationId)}/${encodeURIComponent(alertId)}`)

/** Open → acknowledged. `version` is the one the user saw; 409 `stale_version` when it moved since. */
export const acknowledgeAlert = (organizationId: string, alertId: string, version: number, note: string | null) =>
  postJson<AlertDetail>(`${alerts(organizationId)}/${encodeURIComponent(alertId)}/acknowledge`, { version, note })

export const resolveAlert = (
  organizationId: string,
  alertId: string,
  version: number,
  resolution: OperatorResolution,
  note: string,
) =>
  postJson<AlertDetail>(`${alerts(organizationId)}/${encodeURIComponent(alertId)}/resolve`, {
    version,
    resolution,
    note,
  })

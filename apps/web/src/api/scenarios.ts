import { api, postJson } from './client'
import type { Page, ScenarioChange, ScenarioComparison, ScenarioDetail, ScenarioSummary, ScenarioVersion } from './types'

const scenarios = (organizationId: string) => `/v1/organizations/${encodeURIComponent(organizationId)}/scenarios`

/** Period, changes and note of one version, as the API reads them. */
export interface ScenarioContent {
  from: string
  to: string
  changes: ScenarioChange[]
  note: string | null
}

/** A building's scenarios, newest first. */
export function listScenarios(
  organizationId: string,
  buildingId: string,
  cursor?: string | null,
): Promise<Page<ScenarioSummary>> {
  const query = new URLSearchParams({ buildingId, limit: '25' })
  if (cursor) {
    query.set('cursor', cursor)
  }
  return api<Page<ScenarioSummary>>(`${scenarios(organizationId)}?${query}`)
}

/** Creates a scenario with version 1. 409 `scenario_name_taken` when the building already has the name. */
export const createScenario = (organizationId: string, buildingId: string, name: string, content: ScenarioContent) =>
  postJson<ScenarioDetail>(scenarios(organizationId), { buildingId, name, ...content })

export const getScenario = (organizationId: string, scenarioId: string) =>
  api<ScenarioDetail>(`${scenarios(organizationId)}/${encodeURIComponent(scenarioId)}`)

export const getScenarioVersion = (organizationId: string, scenarioId: string, version: number) =>
  api<ScenarioVersion>(`${scenarios(organizationId)}/${encodeURIComponent(scenarioId)}/versions/${version}`)

/**
 * Saves a new version. `baseVersion` is the latest version the user loaded:
 * 409 `stale_version` when someone saved since; 200 `created: false` when the
 * content equals the latest version.
 */
export const saveScenarioVersion = (
  organizationId: string,
  scenarioId: string,
  baseVersion: number,
  content: ScenarioContent,
) =>
  postJson<ScenarioDetail>(`${scenarios(organizationId)}/${encodeURIComponent(scenarioId)}/versions`, {
    baseVersion,
    ...content,
  })

export const getScenarioComparison = (organizationId: string, scenarioId: string, version: number) =>
  api<ScenarioComparison>(
    `${scenarios(organizationId)}/${encodeURIComponent(scenarioId)}/comparison?${new URLSearchParams({ version: String(version) })}`,
  )

import { api } from './client'
import type { BuildingCosts } from './types'

/** Energy cost of a building between two building-local dates (inclusive, at most 92 days). */
export function getBuildingCosts(
  organizationId: string,
  buildingId: string,
  from: string,
  to: string,
): Promise<BuildingCosts> {
  const query = new URLSearchParams({ from, to })
  return api<BuildingCosts>(
    `/v1/organizations/${encodeURIComponent(organizationId)}/buildings/${encodeURIComponent(buildingId)}/costs?${query}`,
  )
}

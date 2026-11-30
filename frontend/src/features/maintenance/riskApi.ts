import { api } from '../../api/client'
import { problemToApiError } from '../../api/problem'
import type { components } from '../../api/generated/schema'

export type Risk = components['schemas']['MaintenanceRiskResponse']
export type Probabilities = components['schemas']['FaultProbabilities']
export type FaultCause = NonNullable<components['schemas']['FaultCause']>

export const FAULT_CAUSES = ['Soiling', 'Shading', 'StringOutage', 'Derating', 'InverterFault'] as const satisfies readonly FaultCause[]
/** Sort keys of `GET /api/maintenance/risks`; another one is a 400. */
export const RISK_SORT_KEYS = ['risk', 'day', 'installationName', 'likelyCause'] as const
export type RiskSortKey = (typeof RISK_SORT_KEYS)[number]

export const HISTORY_DAYS = 90

export interface RiskQuery {
  cause?: FaultCause
  q?: string
  page: number
  pageSize: number
  sortBy: RiskSortKey
  sortDir: 'asc' | 'desc'
}

/** The latest assessment of every installation. */
export async function listRisks(query: RiskQuery, signal?: AbortSignal) {
  const { data, error, response } = await api.GET('/api/maintenance/risks', { params: { query }, signal })
  if (!data) throw problemToApiError(response.status, error)
  return { items: data.items, totalCount: Number(data.totalCount) }
}

/** One assessment; null when it does not exist. */
export async function getRisk(id: string, signal?: AbortSignal): Promise<Risk | null> {
  const { data, error, response } = await api.GET('/api/maintenance/risks/{id}', { params: { path: { id } }, signal })
  if (response.status === 404) return null
  if (!data) throw problemToApiError(response.status, error)
  return data
}

/** Assessments of the last `HISTORY_DAYS` days, oldest first; days that could not be evaluated are missing. */
export async function getRiskHistory(installationId: string, signal?: AbortSignal): Promise<Risk[]> {
  const { data, error, response } = await api.GET('/api/installations/{installationId}/maintenance-risks', {
    params: { path: { installationId }, query: { days: HISTORY_DAYS } },
    signal,
  })
  if (!data) throw problemToApiError(response.status, error)
  return data.items
}

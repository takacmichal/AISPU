import { api } from '../../api/client'
import { problemToApiError } from '../../api/problem'
import type { components } from '../../api/generated/schema'
import type { Risk } from './riskApi'

export type Recommendation = components['schemas']['MaintenanceRecommendationResponse']
export type RecommendationState = components['schemas']['RecommendationState']
export type MaintenanceAction = components['schemas']['MaintenanceAction']

export const RECOMMENDATION_STATES = ['Proposed', 'Accepted', 'Rejected'] as const satisfies readonly RecommendationState[]
/** Limit of the API (`MaintenanceRecommendation.ReasonMaxLength`). */
export const REASON_MAX = 1000
/** Page size limit of the API. */
const MAX_PAGE_SIZE = 100

export interface RecommendationQuery {
  state?: RecommendationState
  q?: string
  page: number
  pageSize: number
  sortBy: 'expectedLossKwh' | 'createdAt'
  sortDir: 'asc' | 'desc'
}

export async function listRecommendations(query: RecommendationQuery, signal?: AbortSignal) {
  const { data, error, response } = await api.GET('/api/maintenance/recommendations', { params: { query }, signal })
  if (!data) throw problemToApiError(response.status, error)
  return { items: data.items, totalCount: Number(data.totalCount) }
}

/**
 * Recommendations that come from one assessment. The API cannot filter by it, so the newest ones of installations with
 * this name are searched (the name is not unique).
 */
export async function listRecommendationsOf(risk: Pick<Risk, 'id' | 'installationName'>, signal?: AbortSignal) {
  const { items } = await listRecommendations(
    { q: risk.installationName, page: 1, pageSize: MAX_PAGE_SIZE, sortBy: 'createdAt', sortDir: 'desc' },
    signal,
  )
  return items.filter((item) => item.assessmentId === risk.id)
}

/** One recommendation; null when it does not exist (the daily evaluation removes outdated proposals). */
export async function getRecommendation(id: string): Promise<Recommendation | null> {
  const { data, error, response } = await api.GET('/api/maintenance/recommendations/{id}', { params: { path: { id } } })
  if (response.status === 404) return null
  if (!data) throw problemToApiError(response.status, error)
  return data
}

/** What the user saw. `updatedAt` must go back as the same text: a `Date` drops the microseconds, which is a 409. */
export type Seen = Pick<Recommendation, 'id' | 'updatedAt'>

export async function acceptRecommendation({ id, updatedAt }: Seen): Promise<Recommendation> {
  const { data, error, response } = await api.POST('/api/maintenance/recommendations/{id}/accept', {
    params: { path: { id } },
    body: { updatedAt },
  })
  if (!data) throw problemToApiError(response.status, error)
  return data
}

export async function rejectRecommendation({ id, updatedAt }: Seen, reason: string): Promise<Recommendation> {
  const { data, error, response } = await api.POST('/api/maintenance/recommendations/{id}/reject', {
    params: { path: { id } },
    body: { updatedAt, reason },
  })
  if (!data) throw problemToApiError(response.status, error)
  return data
}

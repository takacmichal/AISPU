import { ApiError } from '../../api/problem'
import { getRecommendation, type Recommendation } from './recommendationApi'
import { T } from './texts'

/** The recommendation is not what the user saw any more: changed or decided (409), or removed (404). */
export const isStale = (error: unknown): error is ApiError =>
  error instanceof ApiError && (error.status === 409 || error.status === 404)

/**
 * The API explains a 409 in English and without a code, so the reason is found from the current recommendation.
 * `current` is null when it no longer exists.
 */
export async function resolveStale(
  error: ApiError,
  seen: Recommendation,
  decision: 'accept' | 'reject',
): Promise<{ current: Recommendation | null; notice: string }> {
  const reasons = T.recommendation.stale
  if (error.status === 404) return { current: null, notice: reasons.removed }
  let current: Recommendation | null
  try {
    current = await getRecommendation(seen.id)
  } catch {
    return { current: seen, notice: reasons.unknown }
  }
  if (!current) return { current, notice: reasons.removed }
  if (current.state !== 'Proposed') return { current, notice: reasons.decided }
  if (current.updatedAt !== seen.updatedAt) return { current, notice: reasons.changed }
  // The other reason to refuse the same version: the visit of the inspection was moved or cancelled.
  const visitGone = decision === 'accept' && current.action === 'PreventiveInspection'
  return { current, notice: visitGone ? reasons.visitGone : reasons.unknown }
}

import { useSearchParams } from 'react-router-dom'
import { EmptyState } from '../../components/EmptyState'
import { PageHeader } from '../../components/PageHeader'
import { Pager } from '../../components/Pager'
import { Skeleton } from '../../components/Skeleton'
import { FilterSelect, Toolbar } from '../../components/Toolbar'
import { useLoad } from '../../components/useLoad'
import { MESSAGES } from '../../lib/messages'
import './maintenance.css'
import { MaintenanceViews } from './MaintenanceViews'
import { RecommendationCard } from './RecommendationCard'
import { RECOMMENDATION_STATES, listRecommendations } from './recommendationApi'
import { RECOMMENDATION_STATE_LABELS, T } from './texts'

const TEXT = T.recommendation
const PAGE_SIZE = 10
const ALL = 'all'

/** `/maintenance/recommendations`: recommendations to decide about, by default the proposed ones; the filter is in the URL. */
export default function RecommendationsPage() {
  const [params, setParams] = useSearchParams()
  const wanted = params.get('state')
  const state = wanted === ALL ? undefined : (RECOMMENDATION_STATES.find((s) => s === wanted) ?? 'Proposed')
  const page = Math.max(1, Math.trunc(Number(params.get('page'))) || 1)

  const { data, loading, error, reload } = useLoad(
    (signal) =>
      listRecommendations(
        // Proposals by the expected loss (and so by priority), the history from the newest.
        { state, page, pageSize: PAGE_SIZE, sortBy: state === 'Proposed' ? 'expectedLossKwh' : 'createdAt', sortDir: 'desc' },
        signal,
      ),
    JSON.stringify([state, page]),
  )

  function update(nextState: string, nextPage: number) {
    const next = new URLSearchParams()
    if (nextState !== 'Proposed') next.set('state', nextState)
    if (nextPage > 1) next.set('page', String(nextPage))
    setParams(next, { replace: true })
  }

  return (
    <section className="risk-list">
      <PageHeader title={T.list.title} subtitle={TEXT.subtitle} />
      <MaintenanceViews />
      <p role="note" className="risk-note">
        {TEXT.note}
      </p>
      <Toolbar>
        <FilterSelect
          label={TEXT.stateFilter}
          value={state ?? ALL}
          onChange={(value) => update(value, 1)}
          options={[
            ...RECOMMENDATION_STATES.map((s) => ({ value: s, label: RECOMMENDATION_STATE_LABELS[s] })),
            { value: ALL, label: TEXT.allStates },
          ]}
        />
      </Toolbar>
      {loading && <Skeleton lines={6} label={TEXT.loading} />}
      {error && (
        <>
          <p role="alert" className="alert">
            {TEXT.listError}
          </p>
          <button type="button" className="btn" onClick={reload}>
            {MESSAGES.retry}
          </button>
        </>
      )}
      {data && data.items.length === 0 && <EmptyState title={state === 'Proposed' ? TEXT.emptyProposed : TEXT.empty} />}
      {data && data.items.length > 0 && (
        <div className="recommendation-list">
          {data.items.map((item) => (
            <RecommendationCard key={item.id} recommendation={item} />
          ))}
        </div>
      )}
      {data && data.totalCount > 0 && (
        <Pager page={page} pageSize={PAGE_SIZE} totalCount={data.totalCount} onPageChange={(next) => update(state ?? ALL, next)} />
      )}
    </section>
  )
}

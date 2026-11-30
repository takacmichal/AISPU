import { useId } from 'react'
import { Link, useParams } from 'react-router-dom'
import { EmptyState } from '../../components/EmptyState'
import { KeyValueList } from '../../components/KeyValueList'
import { PageHeader } from '../../components/PageHeader'
import { ProgressBar } from '../../components/ProgressBar'
import { Skeleton } from '../../components/Skeleton'
import { useLoad } from '../../components/useLoad'
import { formatDate, formatDateTime, formatNumber } from '../../lib/format'
import { MESSAGES } from '../../lib/messages'
import { RiskExplanation } from '../assistant/RiskExplanation'
import './maintenance.css'
import { RecommendationCard } from './RecommendationCard'
import { listRecommendationsOf } from './recommendationApi'
import { dailySeries, isAlert, isOutdated, rankedClasses } from './risk'
import { getRisk, getRiskHistory, type Risk } from './riskApi'
import { RiskBadge } from './RiskBadge'
import { RiskTrendChart } from './RiskTrendChart'
import { CAUSE_LABELS, CLASS_LABELS, T, UNVERIFIED_CAUSES } from './texts'

/** `/maintenance/risks/:id`: one assessment with the class probabilities and the trend of its installation. */
export default function RiskDetailPage() {
  const { id = '' } = useParams()
  const { data: risk, loading, error, reload } = useLoad((signal) => getRisk(id, signal), id)
  const back = (
    <Link to="/maintenance" className="btn">
      {T.detail.back}
    </Link>
  )

  if (loading) return <Skeleton lines={6} label={T.detail.loading} />
  if (error)
    return (
      <div className="risk-detail">
        <p role="alert" className="alert">
          {T.detail.error}
        </p>
        <div className="risk-detail__actions">
          <button type="button" className="btn" onClick={reload}>
            {MESSAGES.retry}
          </button>
          {back}
        </div>
      </div>
    )
  if (!risk)
    return (
      <div className="risk-detail">
        <EmptyState title={T.detail.notFound} />
        <div className="risk-detail__actions">{back}</div>
      </div>
    )

  return (
    <section className="risk-detail">
      <PageHeader
        title={risk.installationName}
        status={<RiskBadge risk={risk} />}
        subtitle={T.detail.subtitle(formatDate(risk.day))}
        actions={
          <>
            {back}
            <Link to={`/installations/${risk.installationId}`} className="btn btn--primary">
              {T.detail.openInstallation}
            </Link>
          </>
        }
      />
      <p role="note" className="risk-note">
        {T.list.scoreNote}
      </p>
      {isOutdated(risk.day) && (
        <p role="note" className="risk-note risk-note--warning">
          {T.detail.outdated}
        </p>
      )}
      {risk.likelyCause && UNVERIFIED_CAUSES.includes(risk.likelyCause) && (
        <p role="note" className="risk-note risk-note--warning">
          {T.detail.unverified}
        </p>
      )}
      <div className="risk-detail__grid">
        <div className="card">
          <h3>{T.detail.summary}</h3>
          <KeyValueList
            items={[
              { label: T.risk, value: formatNumber(risk.risk) },
              { label: T.detail.threshold, value: formatNumber(risk.riskThreshold) },
              { label: T.cause, value: risk.likelyCause ? CAUSE_LABELS[risk.likelyCause] : T.detail.noCause },
              { label: T.day, value: formatDate(risk.day) },
              { label: T.detail.assessedAt, value: formatDateTime(risk.assessedAt) },
              { label: T.model, value: <span className="risk-model">{risk.modelVersion}</span> },
            ]}
          />
        </div>
        <ClassProbabilities risk={risk} />
      </div>
      <RiskExplanation key={risk.id} assessmentId={risk.id} />
      {isAlert(risk) && <RiskRecommendation risk={risk} />}
      <RiskHistory installationId={risk.installationId} />
    </section>
  )
}

function ClassProbabilities({ risk }: { risk: Risk }) {
  const id = useId()
  return (
    <div className="card">
      <h3 id={id}>{T.detail.classes}</h3>
      <p className="risk-detail__hint">{T.detail.classesNote}</p>
      <ul className="risk-classes" aria-labelledby={id}>
        {rankedClasses(risk.probabilities).map(({ key, value }) => (
          <li key={key}>
            <ProgressBar label={CLASS_LABELS[key]} hideLabel={false} value={value} max={1} valueText={formatNumber(value, 3)} />
          </li>
        ))}
      </ul>
    </div>
  )
}

/** Only an alert can have a recommendation. Loaded on its own, like the history. */
function RiskRecommendation({ risk }: { risk: Risk }) {
  const { data, loading, error, reload } = useLoad((signal) => listRecommendationsOf(risk, signal), risk.id)
  if (data && data.length > 0)
    return data.map((item) => <RecommendationCard key={item.id} recommendation={item} linkRisk={false} />)
  return (
    <div className="card">
      <h3>{T.recommendation.title}</h3>
      {loading && <Skeleton lines={4} label={T.recommendation.loading} />}
      {error && (
        <>
          <p role="alert" className="alert">
            {T.recommendation.error}
          </p>
          <button type="button" className="btn" onClick={reload}>
            {MESSAGES.retry}
          </button>
        </>
      )}
      {data && (
        <>
          <p>{T.recommendation.noneForRisk}</p>
          <Link to="/maintenance/recommendations?state=all">{T.recommendation.showAll}</Link>
        </>
      )}
    </div>
  )
}

/** Loaded on its own, so a failed history does not hide the assessment. */
function RiskHistory({ installationId }: { installationId: string }) {
  const { data, loading, error, reload } = useLoad((signal) => getRiskHistory(installationId, signal), installationId)
  const points = dailySeries(data ?? [])
  return (
    <div className="card">
      <h3>{T.history.title}</h3>
      {loading && <Skeleton lines={4} label={T.history.loading} />}
      {error && (
        <>
          <p role="alert" className="alert">
            {T.history.error}
          </p>
          <button type="button" className="btn" onClick={reload}>
            {MESSAGES.retry}
          </button>
        </>
      )}
      {!loading && !error && points.length === 0 && <EmptyState title={T.history.empty} />}
      {points.length > 0 && (
        <>
          <p className="risk-detail__hint">{T.history.note}</p>
          <RiskTrendChart points={points} />
        </>
      )}
    </div>
  )
}

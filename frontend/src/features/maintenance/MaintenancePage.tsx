import { Link, useNavigate, useSearchParams } from 'react-router-dom'
import { DataTable, type Column } from '../../components/DataTable'
import { PageHeader } from '../../components/PageHeader'
import { FilterSelect, Toolbar } from '../../components/Toolbar'
import { useLoad } from '../../components/useLoad'
import { formatDate, formatNumber } from '../../lib/format'
import './maintenance.css'
import { MaintenanceViews } from './MaintenanceViews'
import { isOutdated } from './risk'
import { FAULT_CAUSES, RISK_SORT_KEYS, listRisks, type Risk } from './riskApi'
import { RiskBadge } from './RiskBadge'
import { CAUSE_LABELS, T } from './texts'

const PAGE_SIZE = 20

const columns: Column<Risk>[] = [
  {
    key: 'installationName',
    header: T.list.installation,
    sortable: true,
    render: (r) => <Link to={`/maintenance/risks/${r.id}`}>{r.installationName}</Link>,
  },
  {
    key: 'risk',
    header: T.risk,
    sortable: true,
    render: (r) => (
      <span className="risk-cell">
        <strong>{formatNumber(r.risk)}</strong>
        <RiskBadge risk={r} />
      </span>
    ),
  },
  { key: 'likelyCause', header: T.cause, sortable: true, render: (r) => (r.likelyCause ? CAUSE_LABELS[r.likelyCause] : '–') },
  {
    key: 'day',
    header: T.day,
    sortable: true,
    render: (r) => (
      <span className="risk-cell">
        <span>{formatDate(r.day)}</span>
        {isOutdated(r.day) && <span className="badge badge--muted">{T.list.outdated}</span>}
      </span>
    ),
  },
  { key: 'model', header: T.model, render: (r) => <span className="risk-model">{r.modelVersion}</span> },
]

/** `/maintenance`: the latest fault risk of every installation; filter, search, sorting and page live in the URL. */
export default function MaintenancePage() {
  const [params, setParams] = useSearchParams()
  const navigate = useNavigate()

  const cause = FAULT_CAUSES.find((c) => c === params.get('cause'))
  const q = params.get('q') ?? ''
  const page = Math.max(1, Math.trunc(Number(params.get('page'))) || 1)
  const sortBy = RISK_SORT_KEYS.find((key) => key === params.get('sort')) ?? 'risk'
  // The riskiest installations come first unless the user sorts by something else.
  const dir = params.get('dir')
  const sortDir = dir === 'asc' || dir === 'desc' ? dir : sortBy === 'risk' ? 'desc' : 'asc'

  const { data, loading, error } = useLoad(
    (signal) => listRisks({ cause, q: q || undefined, page, pageSize: PAGE_SIZE, sortBy, sortDir }, signal),
    JSON.stringify([cause, q, page, sortBy, sortDir]),
  )

  function update(changes: Record<string, string | null>) {
    const next = new URLSearchParams(params)
    for (const [key, value] of Object.entries(changes)) {
      if (value === null || value === '') next.delete(key)
      else next.set(key, value)
    }
    setParams(next, { replace: true })
  }

  return (
    <section className="risk-list">
      <PageHeader title={T.list.title} subtitle={T.list.subtitle} />
      <MaintenanceViews />
      <p role="note" className="risk-note">
        {T.list.scoreNote}
      </p>
      <Toolbar>
        <FilterSelect
          label={T.list.causeFilter}
          value={cause ?? ''}
          onChange={(value) => update({ cause: value, page: null })}
          options={[{ value: '', label: T.list.allCauses }, ...FAULT_CAUSES.map((c) => ({ value: c, label: CAUSE_LABELS[c] }))]}
        />
      </Toolbar>
      <DataTable
        columns={columns}
        rows={data?.items ?? []}
        rowKey={(r) => r.id}
        page={page}
        pageSize={PAGE_SIZE}
        totalCount={data?.totalCount ?? 0}
        onPageChange={(next) => update({ page: next === 1 ? null : String(next) })}
        sort={{ key: sortBy, direction: sortDir }}
        onSortChange={(next) => update({ sort: next.key, dir: next.direction, page: null })}
        filter={q}
        onFilterChange={(value) => update({ q: value.trim(), page: null })}
        filterLabel={T.list.search}
        loading={loading}
        error={error ? T.list.error : null}
        emptyMessage={cause || q ? T.list.emptyFiltered : T.list.empty}
        onRowClick={(r) => navigate(`/maintenance/risks/${r.id}`)}
      />
    </section>
  )
}

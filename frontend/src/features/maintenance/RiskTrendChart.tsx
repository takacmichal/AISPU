import { useId, useState, type KeyboardEvent, type PointerEvent } from 'react'
import { linePath } from '../../components/charts/chartGeometry'
import '../../components/charts/charts.css'
import { formatDate, formatNumber } from '../../lib/format'
import './maintenance.css'
import type { RiskPoint } from './risk'
import { CAUSE_LABELS, T } from './texts'

const W = 800
const H = 220
/** The right margin holds the label of the threshold, so it never covers the line. */
const M = { top: 12, right: 78, bottom: 28, left: 36 }
const TICKS = [0, 0.5, 1]

function describe(point: RiskPoint): string[] {
  if (point.risk === null) return [formatDate(point.day), T.history.missing]
  return [
    formatDate(point.day),
    T.history.score(formatNumber(point.risk)),
    T.history.threshold(formatNumber(point.threshold)),
    ...(point.cause ? [T.history.causeIs(CAUSE_LABELS[point.cause])] : []),
  ]
}

/**
 * Daily score on a fixed 0 to 1 axis with the alert threshold (own SVG, ADR #224). A day without an assessment breaks the
 * line. The arrow keys or the pointer move a cursor; the table below holds the same values.
 */
export function RiskTrendChart({ points }: { points: readonly RiskPoint[] }) {
  const id = useId()
  const [active, setActive] = useState<number | null>(null)
  const last = points.length - 1
  const innerW = W - M.left - M.right
  const innerH = H - M.top - M.bottom
  const x = (i: number) => M.left + (last > 0 ? (i * innerW) / last : innerW / 2)
  const y = (value: number) => M.top + innerH * (1 - value)

  const assessed = points.filter((p): p is RiskPoint & { risk: number } => p.risk !== null)
  const scores = assessed.map((p) => p.risk)
  const summary = T.history.summary(
    assessed.length,
    formatDate(points[0].day),
    formatDate(points[last].day),
    formatNumber(Math.min(...scores)),
    formatNumber(Math.max(...scores)),
  )
  const current = active !== null && active <= last ? active : null
  const lines = current === null ? [] : describe(points[current])
  const labelled = [...new Set([0, Math.round(last / 2), last])]
  const threshold = points[last].threshold

  function onKeyDown(event: KeyboardEvent) {
    const moves: Record<string, number> = {
      ArrowRight: Math.min(last, (current ?? -1) + 1),
      ArrowLeft: Math.max(0, (current ?? last + 1) - 1),
      Home: 0,
      End: last,
    }
    if (event.key === 'Escape') return setActive(null)
    if (event.key in moves) {
      event.preventDefault()
      setActive(moves[event.key])
    }
  }

  function onPointerMove(event: PointerEvent<HTMLDivElement>) {
    const rect = event.currentTarget.getBoundingClientRect()
    if (rect.width === 0) return
    const svgX = ((event.clientX - rect.left) / rect.width) * W
    setActive(Math.min(last, Math.max(0, Math.round(((svgX - M.left) / innerW) * last))))
  }

  return (
    <figure className="area-chart risk-chart">
      <div className="risk-chart__scroll">
        <div
          className="area-chart__plot risk-chart__plot"
          tabIndex={0}
          role="group"
          aria-label={T.history.label}
          onKeyDown={onKeyDown}
          onPointerMove={onPointerMove}
          onPointerLeave={() => setActive(null)}
          onBlur={() => setActive(null)}
        >
          <svg className="area-chart__svg" viewBox={`0 0 ${W} ${H}`} role="img" aria-label={T.history.title} aria-describedby={`${id}-summary`}>
            {TICKS.map((tick) => (
              <g key={tick}>
                <line className="area-chart__grid" x1={M.left} x2={W - M.right} y1={y(tick)} y2={y(tick)} />
                <text className="area-chart__tick" x={M.left - 8} y={y(tick) + 4} textAnchor="end">
                  {formatNumber(tick)}
                </text>
              </g>
            ))}
            <path className="risk-chart__threshold" d={linePath(points.map((p) => p.threshold), x, y)} />
            <text className="area-chart__tick" x={W - M.right + 8} y={y(threshold) + 4}>
              {T.history.threshold(formatNumber(threshold))}
            </text>
            <path className="risk-chart__line" d={linePath(points.map((p) => p.risk), x, y)} />
            {/* A day between two gaps has no line, so it would be invisible without a point. */}
            {points.map((p, i) =>
              p.risk !== null && (points[i - 1]?.risk ?? null) === null && (points[i + 1]?.risk ?? null) === null ? (
                <circle key={p.day} className="risk-chart__point" cx={x(i)} cy={y(p.risk)} r={4} />
              ) : null,
            )}
            {labelled.map((i) => (
              <text key={i} className="area-chart__tick" x={x(i)} y={H - 6} textAnchor={last > 0 && i === 0 ? 'start' : 'middle'}>
                {formatDate(points[i].day)}
              </text>
            ))}
            {current !== null && (
              <g className="area-chart__cursor">
                <line x1={x(current)} x2={x(current)} y1={M.top} y2={M.top + innerH} />
                {points[current].risk !== null && <circle cx={x(current)} cy={y(points[current].risk)} r={4} />}
              </g>
            )}
          </svg>
          <div className="sr-only" aria-live="polite">
            {lines.join('. ')}
          </div>
          {current !== null && (
            <div
              className={`area-chart__tooltip${(points[current].risk ?? 0) >= 0.5 ? ' risk-chart__tooltip--low' : ''}`}
              role="presentation"
              // Near an edge the tooltip opens towards the middle of the chart.
              style={{ left: `${(x(current) / W) * 100}%`, transform: `translateX(-${(current / Math.max(1, last)) * 100}%)` }}
            >
              <strong>{lines[0]}</strong>
              {lines.slice(1).map((line) => (
                <span key={line}>{line}</span>
              ))}
            </div>
          )}
        </div>
      </div>
      <figcaption id={`${id}-summary`} className="sr-only">
        {summary}
      </figcaption>
      <details className="risk-chart__details">
        <summary>{T.history.table}</summary>
        <div className="data-table__scroll">
          <table>
            <caption className="sr-only">{T.history.tableCaption}</caption>
            <thead>
              <tr>
                <th scope="col">{T.history.colDay}</th>
                <th scope="col">{T.history.colScore}</th>
                <th scope="col">{T.history.colThreshold}</th>
                <th scope="col">{T.history.colCause}</th>
              </tr>
            </thead>
            <tbody>
              {[...assessed].reverse().map((p) => (
                <tr key={p.day}>
                  <th scope="row">{formatDate(p.day)}</th>
                  <td>{formatNumber(p.risk)}</td>
                  <td>{formatNumber(p.threshold)}</td>
                  <td>{p.cause ? CAUSE_LABELS[p.cause] : '–'}</td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      </details>
    </figure>
  )
}

import { isAlert } from './risk'
import type { Risk } from './riskApi'
import { T } from './texts'

/** Whether the score is an alert, as text and not only as a colour. */
export function RiskBadge({ risk }: { risk: Pick<Risk, 'likelyCause'> }) {
  return isAlert(risk) ? (
    <span className="badge badge--warning">{T.alert}</span>
  ) : (
    <span className="badge">{T.belowThreshold}</span>
  )
}

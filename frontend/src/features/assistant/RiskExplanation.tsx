import { useId, useState } from 'react'
import './assistant.css'
import { assistantErrorMessage, explainRisk } from './assistantApi'
import { T } from './texts'

/** Card with an AI explanation of one fault risk assessment; loaded only on request. */
export function RiskExplanation({ assessmentId }: { assessmentId: string }) {
  const titleId = useId()
  const [text, setText] = useState<string | null>(null)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<string | null>(null)

  async function explain() {
    setBusy(true)
    setError(null)
    try {
      setText(await explainRisk(assessmentId))
    } catch (failure) {
      setError(assistantErrorMessage(failure))
    } finally {
      setBusy(false)
    }
  }

  return (
    <div className="card assistant-result" aria-labelledby={titleId} role="region">
      <h3 id={titleId}>{T.risk.title}</h3>
      {text !== null && (
        <>
          <p className="assistant-result__text">{text}</p>
          <p role="note" className="assistant-note">
            {T.disclaimer}
          </p>
        </>
      )}
      {busy && (
        <p role="status" className="risk-detail__hint">
          {T.risk.loading}
        </p>
      )}
      {error && (
        <p role="alert" className="alert">
          {error}
        </p>
      )}
      <div className="btn-row">
        <button type="button" className="btn" disabled={busy} aria-busy={busy || undefined} onClick={() => void explain()}>
          {text === null ? T.risk.explain : T.risk.again}
        </button>
      </div>
    </div>
  )
}

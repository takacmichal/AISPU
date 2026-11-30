import { useCallback, useEffect, useId, useRef, useState } from 'react'
import { Link } from 'react-router-dom'
import { userMessage } from '../../api/problem'
import { Dialog } from '../../components/Dialog'
import { KeyValueList } from '../../components/KeyValueList'
import { FormField } from '../../components/forms'
import { useConfirm } from '../../components/confirm'
import { useToast } from '../../components/toast'
import { useFormSubmit } from '../../components/useFormSubmit'
import { formatCurrency, formatDate, formatDateTime, formatNumber } from '../../lib/format'
import { MESSAGES } from '../../lib/messages'
import { TicketDraftPanel } from '../assistant/TicketDraftPanel'
import { PriorityBadge } from '../tickets/TicketBadges'
import { isStale, resolveStale } from './decision'
import './maintenance.css'
import { REASON_MAX, acceptRecommendation, rejectRecommendation, type Recommendation } from './recommendationApi'
import { ACTION_LABELS, CAUSE_LABELS, RECOMMENDATION_STATE_LABELS, RECOMMENDATION_STATE_TONES, T } from './texts'

const TEXT = T.recommendation

interface RecommendationCardProps {
  recommendation: Recommendation
  /** False on the detail of the same assessment. */
  linkRisk?: boolean
}

/**
 * A recommendation with its costs and the decision about it. The card keeps the result of the decision, so the link to
 * the ticket stays visible in a list of proposals; use the id as its key.
 */
export function RecommendationCard({ recommendation, linkRisk = true }: RecommendationCardProps) {
  const id = useId()
  const ref = useRef<HTMLElement>(null)
  const confirm = useConfirm()
  const toast = useToast()
  const [current, setCurrent] = useState(recommendation)
  const [removed, setRemoved] = useState(false)
  const [notice, setNotice] = useState<string | null>(null)
  const [busy, setBusy] = useState(false)
  const [rejecting, setRejecting] = useState(false)
  /** Number of finished decisions; the buttons may be gone after one, so the focus moves to the card. */
  const [settled, setSettled] = useState(0)

  useEffect(() => {
    if (settled > 0) ref.current?.focus()
  }, [settled])

  /** Shows the result, or the current version with a reason when the user decided about an outdated one. */
  const decide = useCallback(
    async (decision: 'accept' | 'reject', send: () => Promise<Recommendation>) => {
      setBusy(true)
      setNotice(null)
      try {
        setCurrent(await send())
        toast.success(decision === 'accept' ? TEXT.acceptedToast : TEXT.rejectedToast)
      } catch (error) {
        if (!isStale(error)) throw error
        const result = await resolveStale(error, current, decision)
        if (result.current) setCurrent(result.current)
        else setRemoved(true)
        setNotice(result.notice)
      } finally {
        setBusy(false)
      }
      setRejecting(false)
      setSettled((count) => count + 1)
    },
    [current, toast],
  )

  async function accept() {
    const ok = await confirm({
      title: TEXT.acceptTitle,
      message: TEXT.acceptMessage(ACTION_LABELS[current.action], current.installationName),
      confirmLabel: TEXT.accept,
    })
    if (!ok) return
    try {
      await decide('accept', () => acceptRecommendation(current))
    } catch (error) {
      setNotice(userMessage(error))
    }
  }

  const open = current.state === 'Proposed' && !removed
  const monitor = current.action === 'Monitor'

  return (
    <article ref={ref} tabIndex={-1} className="card recommendation" aria-labelledby={`${id}-action ${id}-source`}>
      <header className="recommendation__head">
        <h3 id={`${id}-action`}>{ACTION_LABELS[current.action]}</h3>
        <span className={`badge badge--${RECOMMENDATION_STATE_TONES[current.state]}`}>
          {RECOMMENDATION_STATE_LABELS[current.state]}
        </span>
      </header>
      <p id={`${id}-source`} className="risk-detail__hint">
        {linkRisk ? (
          <Link to={`/maintenance/risks/${current.assessmentId}`}>{current.installationName}</Link>
        ) : (
          current.installationName
        )}
        {` · ${TEXT.source(formatDate(current.day))}`}
      </p>
      {notice && (
        <p role="alert" className="alert">
          {notice}
        </p>
      )}
      <KeyValueList
        items={[
          { label: T.cause, value: current.likelyCause ? CAUSE_LABELS[current.likelyCause] : '–' },
          { label: TEXT.cost, value: formatCurrency(current.costEur) },
          {
            label: TEXT.expectedLoss,
            value: `${formatNumber(current.expectedLossKwh, 1)} kWh (${formatCurrency(current.expectedLossEur)})`,
          },
          { label: TEXT.netBenefit, value: formatCurrency(current.netBenefitEur) },
          { label: TEXT.dueOn, value: formatDate(current.dueOn) },
          { label: TEXT.priority, value: <PriorityBadge priority={current.priority} /> },
        ]}
      />
      <h4>{TEXT.rationale}</h4>
      <p className="recommendation__text">{current.rationale}</p>

      {current.state !== 'Proposed' && <Decision recommendation={current} />}
      {open && monitor && <p className="risk-detail__hint">{TEXT.monitorHint}</p>}
      {open && (
        <div className="btn-row">
          {!monitor && (
            <button type="button" className="btn btn--primary" disabled={busy} onClick={() => void accept()}>
              {TEXT.accept}
            </button>
          )}
          <button type="button" className="btn btn--ghost" disabled={busy} onClick={() => setRejecting(true)}>
            {TEXT.reject}
          </button>
        </div>
      )}
      {open && <TicketDraftPanel recommendationId={current.id} installationId={current.installationId} />}
      {rejecting && (
        <RejectDialog
          onClose={() => setRejecting(false)}
          onReject={(reason) => decide('reject', () => rejectRecommendation(current, reason))}
        />
      )}
    </article>
  )
}

function Decision({ recommendation }: { recommendation: Recommendation }) {
  return (
    <div className="recommendation__decision">
      <p>{TEXT.decidedAt(formatDateTime(recommendation.decidedAt))}</p>
      {recommendation.rejectionReason && (
        <>
          <h4>{TEXT.reason}</h4>
          <p className="recommendation__text">{recommendation.rejectionReason}</p>
        </>
      )}
      {recommendation.ticketId && (
        <Link to={`/tickets/${recommendation.ticketId}`} className="btn btn--primary">
          {TEXT.openTicket}
        </Link>
      )}
    </div>
  )
}

interface RejectDialogProps {
  onClose: () => void
  /** Rejects with an error that the user can fix or retry here; the card handles the others and closes the dialog. */
  onReject: (reason: string) => Promise<void>
}

function RejectDialog({ onClose, onReject }: RejectDialogProps) {
  const [reason, setReason] = useState('')
  const [clientError, setClientError] = useState<string | null>(null)
  const send = useCallback(() => onReject(reason.trim()), [onReject, reason])
  const { busy, fieldErrors, formError, submit, clearFieldError } = useFormSubmit(send)

  async function onConfirm() {
    const length = reason.trim().length
    const error = length === 0 ? TEXT.reasonRequired : length > REASON_MAX ? TEXT.reasonTooLong : null
    setClientError(error)
    if (!error) await submit()
  }

  return (
    <Dialog title={TEXT.rejectTitle} onClose={onClose}>
      <p>{TEXT.rejectHint}</p>
      <FormField label={TEXT.reason} required errors={clientError ? [clientError] : fieldErrors.reason}>
        {(props) => (
          <textarea
            {...props}
            required
            rows={4}
            value={reason}
            onChange={(event) => {
              setReason(event.target.value)
              setClientError(null)
              clearFieldError('reason')
            }}
          />
        )}
      </FormField>
      {formError && (
        <p role="alert" className="form-error">
          {formError}
        </p>
      )}
      <div className="dialog__actions">
        <button type="button" className="btn btn--ghost" disabled={busy} onClick={onClose}>
          {MESSAGES.cancel}
        </button>
        <button type="button" className="btn btn--danger" disabled={busy} onClick={() => void onConfirm()}>
          {TEXT.reject}
        </button>
      </div>
    </Dialog>
  )
}

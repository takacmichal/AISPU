import { useId, useState } from 'react'
import { createSearchParams, useNavigate } from 'react-router-dom'
import type { TicketPrefill } from '../tickets/TicketCreatePage'
import { FormField } from '../../components/forms'
import { useToast } from '../../components/toast'
import { DESCRIPTION_MAX, TITLE_MAX } from '../tickets/ticketsApi'
import './assistant.css'
import { assistantErrorMessage, draftTicket, type TicketDraft } from './assistantApi'
import { T } from './texts'

const TEXT = T.draft

interface TicketDraftPanelProps {
  recommendationId: string
  installationId: string
}

/**
 * AI draft of a ticket for a recommendation: editable title and description, copy to the clipboard, or open the new
 * ticket form prefilled. Nothing is saved here.
 */
export function TicketDraftPanel({ recommendationId, installationId }: TicketDraftPanelProps) {
  const titleId = useId()
  const navigate = useNavigate()
  const toast = useToast()
  const [draft, setDraft] = useState<TicketDraft | null>(null)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<string | null>(null)

  async function generate() {
    setBusy(true)
    setError(null)
    try {
      const result = await draftTicket(recommendationId)
      setDraft({
        ...result,
        title: result.title.slice(0, TITLE_MAX),
        description: result.description.slice(0, DESCRIPTION_MAX),
      })
    } catch (failure) {
      setError(assistantErrorMessage(failure))
    } finally {
      setBusy(false)
    }
  }

  async function copy() {
    if (!draft?.available) return
    try {
      if (!navigator.clipboard) throw new Error('Clipboard is not available')
      await navigator.clipboard.writeText(`${draft.title}\n\n${draft.description}`)
      toast.success(TEXT.copied)
    } catch {
      toast.error(TEXT.copyFailed)
    }
  }

  function create() {
    if (!draft?.available) return
    // Only the id goes to the URL; the drafted text is passed in the router state.
    const state: TicketPrefill = { title: draft.title, description: draft.description }
    navigate({ pathname: '/tickets/new', search: `?${createSearchParams({ installationId }).toString()}` }, { state })
  }

  const generateButton = (
    <button type="button" className="btn" disabled={busy} aria-busy={busy || undefined} onClick={() => void generate()}>
      {draft ? TEXT.again : TEXT.generate}
    </button>
  )

  const closeButton = (
    <button type="button" className="btn btn--ghost" onClick={() => setDraft(null)}>
      {TEXT.close}
    </button>
  )

  return (
    <div className="assistant-draft">
      {draft && !draft.available ? (
        // The AI refused (safety block): the description only says why, so there is nothing to edit or create.
        <section className="assistant-result" aria-labelledby={titleId}>
          <h4 id={titleId}>{TEXT.title}</h4>
          <p role="note" className="assistant-note assistant-note--warning">
            {draft.description}
          </p>
          <div className="btn-row">
            {generateButton}
            {closeButton}
          </div>
        </section>
      ) : draft ? (
        <section className="assistant-result" aria-labelledby={titleId}>
          <h4 id={titleId}>{TEXT.title}</h4>
          <p role="note" className="assistant-note">
            {T.disclaimer} {TEXT.notSaved}
          </p>
          <FormField label={TEXT.ticketTitle}>
            {(props) => (
              <input
                {...props}
                type="text"
                maxLength={TITLE_MAX}
                value={draft.title}
                onChange={(event) => setDraft({ ...draft, title: event.target.value })}
              />
            )}
          </FormField>
          <FormField label={TEXT.ticketDescription}>
            {(props) => (
              <textarea
                {...props}
                rows={6}
                maxLength={DESCRIPTION_MAX}
                value={draft.description}
                onChange={(event) => setDraft({ ...draft, description: event.target.value })}
              />
            )}
          </FormField>
          <div className="btn-row">
            <button type="button" className="btn" onClick={() => void copy()}>
              {TEXT.copy}
            </button>
            <button type="button" className="btn btn--ghost" onClick={create}>
              {TEXT.create}
            </button>
            {generateButton}
            {closeButton}
          </div>
        </section>
      ) : (
        <div className="btn-row">{generateButton}</div>
      )}
      {busy && (
        <p role="status" className="risk-detail__hint">
          {TEXT.loading}
        </p>
      )}
      {error && (
        <p role="alert" className="alert">
          {error}
        </p>
      )}
    </div>
  )
}

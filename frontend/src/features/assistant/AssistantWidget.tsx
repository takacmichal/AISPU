import { useEffect, useId, useRef, useState, type FormEvent, type KeyboardEvent } from 'react'
import './assistant.css'
import {
  MESSAGE_MAX,
  assistantErrorMessage,
  expiredConversationMessage,
  historyToSend,
  sendChat,
  type ChatMessage,
} from './assistantApi'
import { T } from './texts'

const TEXT = T.chat

/**
 * Floating AI assistant of every signed-in page. Lives in the app shell, so the conversation survives navigation and
 * is gone after sign-out (the shell unmounts). Replies are plain text, never HTML.
 */
export function AssistantWidget() {
  const id = useId()
  const panelId = `${id}-panel`
  const titleId = `${id}-title`
  const hintId = `${id}-hint`
  const counterId = `${id}-counter`
  const [open, setOpen] = useState(false)
  const [messages, setMessages] = useState<ChatMessage[]>([])
  const [text, setText] = useState('')
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const buttonRef = useRef<HTMLButtonElement>(null)
  const inputRef = useRef<HTMLTextAreaElement>(null)
  const bodyRef = useRef<HTMLDivElement>(null)
  const pending = useRef<AbortController | null>(null)

  useEffect(() => {
    if (open) inputRef.current?.focus()
  }, [open])

  // Keep the newest message in view.
  useEffect(() => {
    const body = bodyRef.current
    if (body) body.scrollTop = body.scrollHeight
  }, [messages, busy, error, open])

  useEffect(() => () => pending.current?.abort(), [])

  function close() {
    setOpen(false)
    buttonRef.current?.focus()
  }

  function newConversation() {
    pending.current?.abort()
    pending.current = null
    setMessages([])
    setText('')
    setError(null)
    setBusy(false)
    inputRef.current?.focus()
  }

  async function send() {
    const message = text.trim()
    if (!message || busy || message.length > MESSAGE_MAX) return
    const before = messages
    const next: ChatMessage[] = [...before, { role: 'user', text: message }]
    const controller = new AbortController()
    pending.current = controller
    setMessages(next)
    setText('')
    setError(null)
    setBusy(true)
    try {
      const { reply, replySignature } = await sendChat(historyToSend(next), controller.signal)
      setMessages([...next, { role: 'model', text: reply, signature: replySignature }])
    } catch (failure) {
      if (controller.signal.aborted) return
      // The question goes back to the input, so the history keeps alternating user and assistant messages.
      // A rejected signature means the history is no longer valid: it is dropped and the question can be sent again.
      const expired = expiredConversationMessage(failure)
      setMessages(expired ? [] : before)
      setText(message)
      setError(expired ?? assistantErrorMessage(failure))
    } finally {
      if (pending.current === controller) {
        pending.current = null
        setBusy(false)
      }
    }
  }

  function onSubmit(event: FormEvent) {
    event.preventDefault()
    void send()
  }

  function onInputKeyDown(event: KeyboardEvent<HTMLTextAreaElement>) {
    if (event.key === 'Enter' && !event.shiftKey && !event.nativeEvent.isComposing) {
      event.preventDefault()
      void send()
    }
  }

  function onPanelKeyDown(event: KeyboardEvent<HTMLElement>) {
    if (event.key === 'Escape') {
      event.stopPropagation()
      close()
    }
  }

  const last = messages[messages.length - 1]
  const lastReply = last?.role === 'model' ? last.text : ''
  const canSend = !busy && text.trim().length > 0 && text.trim().length <= MESSAGE_MAX

  return (
    <>
      <button
        ref={buttonRef}
        type="button"
        className="assistant-fab"
        aria-label={TEXT.open}
        title={TEXT.open}
        aria-expanded={open}
        aria-controls={open ? panelId : undefined}
        onClick={() => (open ? close() : setOpen(true))}
      >
        <ChatIcon />
      </button>
      {open && (
        <section
          id={panelId}
          role="dialog"
          aria-modal="false"
          aria-labelledby={titleId}
          className="assistant-panel"
          onKeyDown={onPanelKeyDown}
        >
          <header className="assistant-panel__head">
            <h3 id={titleId}>{TEXT.title}</h3>
            <button
              type="button"
              className="btn btn--ghost btn--sm"
              onClick={newConversation}
              disabled={messages.length === 0 && !busy && !error && text === ''}
            >
              {TEXT.newConversation}
            </button>
            <button type="button" className="icon-btn" aria-label={TEXT.close} title={TEXT.close} onClick={close}>
              <span aria-hidden="true">×</span>
            </button>
          </header>
          <div ref={bodyRef} className="assistant-panel__body">
            <p className="assistant-panel__intro">{TEXT.intro}</p>
            <p role="note" className="assistant-note">
              {T.disclaimer} {T.privacy}
            </p>
            {messages.length > 0 && (
              <ol className="assistant-messages" aria-label={TEXT.messages}>
                {messages.map((message, index) => (
                  <li key={index} className={`assistant-message assistant-message--${message.role}`}>
                    <span className="sr-only">{message.role === 'user' ? TEXT.you : TEXT.assistant}: </span>
                    {message.text}
                  </li>
                ))}
              </ol>
            )}
            {busy && (
              <p role="status" className="assistant-message assistant-message--model assistant-typing">
                {TEXT.typing}
              </p>
            )}
            {error && (
              <p role="alert" className="alert">
                {error}
              </p>
            )}
          </div>
          <p className="sr-only" aria-live="polite">
            {lastReply}
          </p>
          <form className="assistant-panel__form" onSubmit={onSubmit}>
            <label htmlFor={`${id}-input`} className="sr-only">
              {TEXT.input}
            </label>
            <textarea
              ref={inputRef}
              id={`${id}-input`}
              rows={2}
              maxLength={MESSAGE_MAX}
              readOnly={busy}
              placeholder={TEXT.placeholder}
              aria-describedby={`${hintId} ${counterId}`}
              value={text}
              onChange={(event) => setText(event.target.value)}
              onKeyDown={onInputKeyDown}
            />
            <div className="assistant-panel__actions">
              <span id={hintId} className="assistant-panel__hint">
                {TEXT.hint}
              </span>
              <span id={counterId} className="assistant-panel__counter">
                {TEXT.counter(text.length, MESSAGE_MAX)}
              </span>
              <button type="submit" className="btn btn--primary btn--sm" disabled={!canSend} aria-busy={busy || undefined}>
                {TEXT.send}
              </button>
            </div>
          </form>
        </section>
      )}
    </>
  )
}

function ChatIcon() {
  return (
    <svg width="24" height="24" viewBox="0 0 24 24" fill="none" aria-hidden="true">
      <path
        d="M4 5.5A2.5 2.5 0 0 1 6.5 3h11A2.5 2.5 0 0 1 20 5.5v8a2.5 2.5 0 0 1-2.5 2.5H10l-4.5 4v-4h0A2.5 2.5 0 0 1 4 13.5z"
        stroke="currentColor"
        strokeWidth="1.8"
        strokeLinejoin="round"
      />
      <path d="M12 6.5l.9 2.1 2.1.9-2.1.9-.9 2.1-.9-2.1-2.1-.9 2.1-.9z" fill="currentColor" />
    </svg>
  )
}

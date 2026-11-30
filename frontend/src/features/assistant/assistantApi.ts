import { api } from '../../api/client'
import { ApiError, problemToApiError, userMessage } from '../../api/problem'
import type { components } from '../../api/generated/schema'
import { T } from './texts'

export type ChatMessage = components['schemas']['AssistantChatMessage']
export type TicketDraft = components['schemas']['TicketDraftResponse']
export type ChatReply = components['schemas']['AssistantChatResponse']

/** Limits of the API: messages in one request and characters of one message. */
export const MAX_MESSAGES = 20
export const MESSAGE_MAX = 1000

/**
 * The part of the conversation sent to the API: the last `MAX_MESSAGES` messages, starting with a user message so the
 * history the model gets is never cut in the middle of a turn.
 */
export function historyToSend(messages: readonly ChatMessage[]): ChatMessage[] {
  const recent = messages.slice(-MAX_MESSAGES)
  const start = recent.findIndex((message) => message.role === 'user')
  return start < 0 ? [] : recent.slice(start)
}

/**
 * ApiError of an assistant request. A 429 keeps the Slovak `detail` of the API (daily quota, parallel request) and gets
 * the fixed text without it, so the English `title` of a generic rate limit never reaches the user.
 */
function assistantError(status: number, body: unknown): ApiError {
  const error = problemToApiError(status, body)
  if (status !== 429) return error
  const detail = typeof body === 'object' && body !== null ? (body as { detail?: unknown }).detail : undefined
  const message = typeof detail === 'string' && detail.trim() ? detail : T.errors.tooManyRequests
  return new ApiError(status, message, error.fieldErrors)
}

/** Model messages must carry the `signature` of their reply unchanged, otherwise the API refuses the history. */
export async function sendChat(messages: ChatMessage[], signal?: AbortSignal): Promise<ChatReply> {
  const { data, error, response } = await api.POST('/api/assistant/chat', { body: { messages }, signal })
  if (!data) throw assistantError(response.status, error)
  return data
}

export async function explainRisk(assessmentId: string): Promise<string> {
  const { data, error, response } = await api.POST('/api/assistant/risks/{assessmentId}/explanation', {
    params: { path: { assessmentId } },
  })
  if (!data) throw assistantError(response.status, error)
  return data.text
}

export async function draftTicket(recommendationId: string): Promise<TicketDraft> {
  const { data, error, response } = await api.POST('/api/assistant/recommendations/{id}/ticket-draft', {
    params: { path: { id: recommendationId } },
  })
  if (!data) throw assistantError(response.status, error)
  return data
}

const SIGNATURE_FIELD = /^messages\[\d+\]\.signature$/i

/**
 * Message of a 400 about a missing or invalid signature of a model message: the conversation expired or was changed
 * and has to start over. Null for other errors.
 */
export function expiredConversationMessage(error: unknown): string | null {
  if (!(error instanceof ApiError) || error.status !== 400) return null
  const messages = Object.entries(error.fieldErrors)
    .filter(([field]) => SIGNATURE_FIELD.test(field))
    .flatMap(([, texts]) => texts)
  if (messages.length === 0) return null
  return messages[0] || T.errors.expired
}

/** Slovak message for a failed assistant request; the statuses of the AI service have their own texts. */
export function assistantErrorMessage(error: unknown): string {
  if (error instanceof ApiError) {
    if (error.status === 429) return error.message.startsWith('HTTP ') ? T.errors.tooManyRequests : error.message
    if (error.status === 503) return T.errors.notConfigured
    if (error.status === 502) return T.errors.unavailable
    // Field messages of the assistant API are Slovak; the generic `detail` of a 400 is English, so it is never shown.
    if (error.status === 400) return Object.values(error.fieldErrors).flat()[0] || T.errors.invalid
  }
  return userMessage(error)
}

import { api } from '../../api/client'
import { ApiError, problemToApiError, userMessage } from '../../api/problem'
import type { components } from '../../api/generated/schema'
import { T } from './texts'

export type ChatMessage = components['schemas']['AssistantChatMessage']
export type TicketDraft = components['schemas']['TicketDraftResponse']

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

export async function sendChat(messages: ChatMessage[], signal?: AbortSignal): Promise<string> {
  const { data, error, response } = await api.POST('/api/assistant/chat', { body: { messages }, signal })
  if (!data) throw problemToApiError(response.status, error)
  return data.reply
}

export async function explainRisk(assessmentId: string): Promise<string> {
  const { data, error, response } = await api.POST('/api/assistant/risks/{assessmentId}/explanation', {
    params: { path: { assessmentId } },
  })
  if (!data) throw problemToApiError(response.status, error)
  return data.text
}

export async function draftTicket(recommendationId: string): Promise<TicketDraft> {
  const { data, error, response } = await api.POST('/api/assistant/recommendations/{id}/ticket-draft', {
    params: { path: { id: recommendationId } },
  })
  if (!data) throw problemToApiError(response.status, error)
  return data
}

/** Slovak message for a failed assistant request; the statuses of the AI service have their own texts. */
export function assistantErrorMessage(error: unknown): string {
  if (error instanceof ApiError) {
    if (error.status === 429) return T.errors.tooManyRequests
    if (error.status === 503) return T.errors.notConfigured
    if (error.status === 502) return T.errors.unavailable
    if (error.status === 400) {
      const field = Object.values(error.fieldErrors).flat()[0]
      if (field) return field
      return error.message.startsWith('HTTP ') ? T.errors.invalid : error.message
    }
  }
  return userMessage(error)
}

import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { apiGet, apiPost } from './client'

// GitHub #182: grilling questionnaires on cards (grill-with-ui hosted by Antiphon), proposals and agent pages.

export interface GrillSummaryDto {
  id: string
  cardId: string
  topic: string
  owner: string
  decider: string | null
  people: string[]
  questions: number
  open: number
  answered: number
  disputed: number
  handled: number
  lastSeq: number
  queued: number
  finished: boolean
  upstreamCommit: string
  createdAt: string
  pageUrl: string
}

export interface GrillPersonAnswerDto {
  by: string
  at: string
  label: string
  note: string | null
  kind: 'answer' | 'settle'
}

export interface GrillThreadMessageDto {
  who: string
  by: string | null
  text: string
  at: string | null
}

export interface GrillQuestionDto {
  id: string
  title: string
  status: string
  round: number
  kind: string | null
  decisionLabel: string | null
  settledBy: string | null
  disputed: boolean
  removed: string | null
  answers: GrillPersonAnswerDto[]
  history: GrillPersonAnswerDto[]
  thread: GrillThreadMessageDto[]
}

export interface AgentPageDto {
  name: string
  version: number
  kind: string
  title: string | null
  sessionId: string | null
  createdBy: string
  createdAt: string
  url: string
  versions: number[]
}

export interface CardProposalDto {
  id: string
  cardId: string
  sessionId: string | null
  status: 'proposed' | 'accepted' | 'rejected' | 'superseded'
  checkpoint: string
  proposedTitle: string | null
  baseDescription: string
  proposedDescription: string
  diff: string
  added: number
  removed: number
  stale: boolean
  reason: string | null
  proposedBy: string
  createdAt: string
  resolvedBy: string | null
  /** e.g. "accepted automatically at Finish by carol" (#182 follow-up), "accepted with edits", or the reject reason. */
  resolutionNote?: string | null
  revisionNumber: number | null
}

export interface GrillStatusDto {
  session: GrillSummaryDto
  agentAttached: boolean
  questions: GrillQuestionDto[]
  pages: AgentPageDto[]
  proposals: CardProposalDto[]
  skillUrl: string
}

export interface CardDecisionsDto {
  markdown: string
}

export interface StartGrillRequest {
  topic: string
  intent?: string
  people?: string[]
  decider?: string
}

const keys = {
  list: (cardId: string) => ['cards', cardId, 'grill'] as const,
  status: (cardId: string, sessionId: string) => ['cards', cardId, 'grill', sessionId] as const,
  proposals: (cardId: string) => ['cards', cardId, 'proposals'] as const,
  decisions: (cardId: string) => ['cards', cardId, 'decisions'] as const,
}

export function useCardGrills(cardId: string) {
  return useQuery({ queryKey: keys.list(cardId), queryFn: () => apiGet<GrillSummaryDto[]>(`/cards/${cardId}/grill`), staleTime: 5_000 })
}

export function useCardGrill(cardId: string, sessionId: string | null) {
  return useQuery({
    queryKey: keys.status(cardId, sessionId ?? 'none'),
    queryFn: () => apiGet<GrillStatusDto>(`/cards/${cardId}/grill/${sessionId}`),
    enabled: !!sessionId,
    refetchInterval: 5_000,
  })
}

export function useCardDecisions(cardId: string) {
  return useQuery({ queryKey: keys.decisions(cardId), queryFn: () => apiGet<CardDecisionsDto>(`/cards/${cardId}/decisions`), staleTime: 5_000 })
}

export function useCardProposals(cardId: string) {
  return useQuery({ queryKey: keys.proposals(cardId), queryFn: () => apiGet<CardProposalDto[]>(`/cards/${cardId}/proposals`), staleTime: 5_000 })
}

function useInvalidate(cardId: string) {
  const queryClient = useQueryClient()
  return () => queryClient.invalidateQueries({ queryKey: ['cards', cardId] })
}

export function useStartGrill(cardId: string) {
  const invalidate = useInvalidate(cardId)
  return useMutation({
    mutationFn: (request: StartGrillRequest) => apiPost<{ sessionId: string; pageUrl: string }>(`/cards/${cardId}/grill`, request),
    onSuccess: invalidate,
  })
}

export function useSettleQuestion(cardId: string, sessionId: string) {
  const invalidate = useInvalidate(cardId)
  return useMutation({
    mutationFn: ({ question, option, text, reason }: { question: string; option?: string; text?: string; reason?: string }) =>
      apiPost(`/cards/${cardId}/grill/${sessionId}/questions/${question}/settle`, { option, text, reason }),
    onSuccess: invalidate,
  })
}

export function useRequestProposal(cardId: string, sessionId: string) {
  return useMutation({ mutationFn: () => apiPost(`/cards/${cardId}/grill/${sessionId}/propose`, {}) })
}

export function useResumeGrill(cardId: string, sessionId: string) {
  const invalidate = useInvalidate(cardId)
  return useMutation({ mutationFn: () => apiPost(`/cards/${cardId}/grill/${sessionId}/resume`, {}), onSuccess: invalidate })
}

export function useDecideProposal(cardId: string) {
  const invalidate = useInvalidate(cardId)
  return useMutation({
    mutationFn: ({ id, accept, description }: { id: string; accept: boolean; description?: string }) =>
      apiPost<CardProposalDto>(`/cards/${cardId}/proposals/${id}/${accept ? 'accept' : 'reject'}`, { description }),
    onSuccess: invalidate,
  })
}

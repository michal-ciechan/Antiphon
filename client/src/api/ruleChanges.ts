import type { RuleChange, RuleChangeList } from '../features/review/checks/ruleChange'
import { apiGet, apiPost, apiPut } from './client'

/** The change after an action; `note` is what the person should know (an approved change that is not merged yet). */
export interface RuleChangeResult {
  change: RuleChange
  note?: string | null
}

const one = (id: string, action: string) => `/review-learn/proposals/${encodeURIComponent(id)}/${action}`

export const ruleChangesApi = {
  list: (repo: string | null) => apiGet<RuleChangeList>(`/review-learn/changes${repo ? `?repo=${encodeURIComponent(repo)}` : ''}`),
  /** GitHub #372: a rule a person wrote on a finding; it goes on the list and never applies by itself. */
  suggest: (findingId: string, text: string) => apiPost<{ id: string; status: string }>('/review-learn/suggestions', { findingId, text }),
  decide: (id: string, decision: 'approve' | 'dismiss') => apiPost<RuleChangeResult>(one(id, 'decision'), { decision }),
  openPullRequest: (id: string) => apiPost<RuleChangeResult>(one(id, 'pull-request'), {}),
  edit: (id: string, text: string) => apiPut<RuleChangeResult>(one(id, 'text'), { text }),
}

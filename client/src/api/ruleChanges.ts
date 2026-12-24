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
  decide: (id: string, decision: 'approve' | 'dismiss') => apiPost<RuleChangeResult>(one(id, 'decision'), { decision }),
  openPullRequest: (id: string) => apiPost<RuleChangeResult>(one(id, 'pull-request'), {}),
  edit: (id: string, text: string) => apiPut<RuleChangeResult>(one(id, 'text'), { text }),
}

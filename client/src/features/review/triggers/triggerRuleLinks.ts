import type { TriggerRuleScope } from '../../../api/reviewEngine'

export function triggerRuleLink(scope: TriggerRuleScope, key: string) {
  return `/reviews/rules/${scope}?${new URLSearchParams({ key })}`
}

export function teamRuleLink(team: string) {
  return `/reviews/teams/${team.split('/').map(encodeURIComponent).join('/')}`
}

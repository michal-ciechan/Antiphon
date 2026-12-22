import { useQuery } from '@tanstack/react-query'
import { ApiError, getApiErrorMessage } from '../../../api/client'
import { reviewTriggerApi, type TriggerDecision, type TriggerRuleOrigin, type TriggerRuleSettings } from '../../../api/reviewEngine'
import { currentReviewApiMode } from '../reviewApi'

export const triggerQueries = ['reviewTriggerPolicy'] as const
export const triggerKey = (...parts: string[]) => [...triggerQueries, ...parts] as const
export const isLiveReview = () => currentReviewApiMode() === 'http'

export function useTriggerQuery<T>(parts: string[], queryFn: () => Promise<T>) {
  return useQuery({ queryKey: triggerKey(...parts), queryFn, enabled: isLiveReview(), retry: false })
}

export function useTriggerRule(scope: Parameters<typeof reviewTriggerApi.rule>[0], key: string) {
  return useTriggerQuery(['rule', scope, key], async () => {
    try {
      return await reviewTriggerApi.rule(scope, key)
    } catch (error) {
      if (error instanceof ApiError && error.status === 404) return null
      throw error
    }
  })
}

export const triggerError = (error: unknown) => getApiErrorMessage(error, 'Could not complete the request.')
export const triggerDate = (date?: string | null) => date ? new Date(date).toLocaleString() : '—'
export const triggerValue = (value: unknown) =>
  Array.isArray(value) ? value.join(', ') || 'None' : value == null ? '—' : String(value)

/** Suggestion `object`: the settings that are objects or percentages, in words. */
export function triggerSettingText(key: keyof TriggerRuleSettings, settings: TriggerRuleSettings): string {
  const { notify, selector } = settings
  if (key === 'notify') return [notify?.channel, ...(notify?.users ?? []).map((user) => `@${user}`)].filter(Boolean).join(', ') || 'Nobody'
  if (key === 'notifyAtPercent') return settings.notifyAtPercent?.map((percent) => `${percent}%`).join(', ') || 'None'
  if (key === 'selector') {
    const { topic, customProperty: property, layerTeam } = selector ?? {}
    return [topic && `topic ${topic}`, property && `${property.name} is ${property.value}`, layerTeam && `layer team ${layerTeam}`]
      .filter(Boolean).join(', ') || 'None'
  }
  return triggerValue(settings[key])
}

export function decidingRule(decision: TriggerDecision) {
  const { decidingScope, decidingKey, decidingSource, decidingRevision } = decision
  if (!decidingScope) return ''
  const revision = decidingRevision == null ? '' : `, revision ${decidingRevision}`
  return `${decidingScope} ${decidingKey} (${decidingSource}${revision})`
}

export function ruleOrigin(origin: TriggerRuleOrigin) {
  const revision = origin.revision == null ? '' : `, revision ${origin.revision}`
  return `${origin.scope} ${origin.displayName ?? origin.key} (${origin.source}${revision})`
}

import type { TriggerRuleOrigin, TriggerRuleSettings } from '../../../api/reviewEngine'
import { requestSettings } from './requestSettings'
import { triggerSettingText } from './useTriggerPolicy'

export interface RuleField {
  key: keyof TriggerRuleSettings
  label: string
  choices?: string[]
  type?: 'number' | 'boolean' | 'list'
}

export const fields: RuleField[] = [
  { key: 'start', label: 'Start', choices: ['Auto', 'Label', 'Command', 'Off'] },
  { key: 'updates', label: 'Updates', choices: ['Auto', 'Command', 'Off'] },
  { key: 'updateDebounceSeconds', label: 'Update debounce (seconds)', type: 'number' },
  { key: 'updateDebounceMaxSeconds', label: 'Maximum wait after the first unreviewed push (seconds)', type: 'number' },
  { key: 'includeDrafts', label: 'Include drafts', type: 'boolean' },
  { key: 'baseBranches', label: 'Base branches', type: 'list' },
  { key: 'allowSkipLabel', label: 'Allow skip label', type: 'boolean' },
  { key: 'skipLabels', label: 'Skip labels', type: 'list' },
  { key: 'skipAuthors', label: 'Skip authors (* and ? wildcards, e.g. *[bot])', type: 'list' },
  { key: 'onlyAuthors', label: 'Only authors', type: 'list' },
  { key: 'optInLabel', label: 'Opt-in label' },
  { key: 'includePaths', label: 'Include paths', type: 'list' },
  { key: 'excludePaths', label: 'Exclude paths', type: 'list' },
  { key: 'pathMatch', label: 'Path match', choices: ['any', 'all'] },
  { key: 'baseMoved', label: 'Base moved', choices: ['Auto', 'Off'] },
  { key: 'maxChangedFiles', label: 'Maximum changed files for an automatic start', type: 'number' },
  { key: 'maxChangedLines', label: 'Maximum changed lines for an automatic start', type: 'number' },
  { key: 'sizeAction', label: 'Larger PRs start by', choices: ['command', 'label'] },
  { key: 'commandsOnUnenrolledRepos', label: 'Commands on unenrolled repos', type: 'boolean' },
  { key: 'reRequest', label: 'Re-request review on a reviewed head', choices: ['nothing', 'rerun'] },
  { key: 'reviewRequestTeams', label: 'Teams whose review requests count (org/team)', type: 'list' },
  { key: 'reviewRequestTeamsMembership', label: 'Bot must be a member of those teams', choices: ['required', 'not-required'] },
]

/** GitHub #397: shown in a panel of their own, see TeamReviewRequests. */
export const requestFields: RuleField[] = requestSettings.map(({ key, label }) => ({ key, label }))

/** Settings with inputs of their own above, named here for the history. */
const otherLabels: Partial<Record<keyof TriggerRuleSettings, string>> = {
  notify: 'Notify', notifyAtPercent: 'Warn at (% of each limit)', notifyAtUsd: 'Warn at spend (USD)', selector: 'Repositories',
  maxRunsPerDay: 'Maximum runs per day', maxRoundsPerDay: 'Maximum rounds per day', maxUsdPerDay: 'Maximum spend per day (USD)',
  lockedFields: 'Locked', appliesTo: 'Applies to', ownerPosition: 'Code owner position', enrollBySelector: 'Enroll repositories by selector',
  reason: 'Override reason', requireLabel: 'Required label',
}

export const fieldName = (key: keyof TriggerRuleSettings) =>
  [...fields, ...requestFields].find((item) => item.key === key)?.label ?? otherLabels[key] ?? key

/** A setting's value in the words of the editor. */
export function settingText(key: keyof TriggerRuleSettings, settings: TriggerRuleSettings): string {
  const request = settings[key] != null && requestSettings.find((item) => item.key === key)
  if (request) return settings[key] === request.ignore ? 'Ignore' : 'Accept'
  return typeof settings[key] === 'boolean' ? (settings[key] ? 'Yes' : 'No') : triggerSettingText(key, settings)
}

/** Whether two origins are the same rule. */
export const sameLayer = (a: TriggerRuleOrigin | null | undefined, b: TriggerRuleOrigin) =>
  !!a && a.scope.toLowerCase() === b.scope.toLowerCase() && a.key === b.key && a.source === b.source

/** The old required label setting means start by label, with that label. */
export function withoutAlias<T extends { settings: TriggerRuleSettings }>(layer: T): T {
  const label = layer.settings.requireLabel?.trim()
  return label ? { ...layer, settings: { ...layer.settings, start: 'Label', optInLabel: label } } : layer
}

/** What a Files and owners entry, or a rule for the files its team owns, can set. */
export const perFileFields: (keyof TriggerRuleSettings)[] = ['start', 'updates', 'updateDebounceSeconds', 'baseMoved']

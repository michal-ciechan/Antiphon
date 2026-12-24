import type { AttentionItemDto, AttentionKind } from '../../api/attention'
import type { InboxItemDto } from '../../api/asks'
import type { NeedsMeItemDto, NeedsMeLens } from '../../api/teamHome'

/** One list of everything that waits for a person, split by what they have to do. */
export type NeedCategory = 'reviews' | 'fixes' | 'questions' | 'decisions' | 'team' | 'machines' | 'info'

export interface NeedCategoryMeta {
  key: NeedCategory
  title: string
  /** The short form, on the chips. */
  short: string
  hint: string
  color: string
}

export const NEED_CATEGORIES: NeedCategoryMeta[] = [
  { key: 'reviews', title: 'Yours: reviews to decide', short: 'Reviews', hint: 'approve, or ask for another round', color: 'pink' },
  { key: 'fixes', title: 'Yours: needs a fix', short: 'To fix', hint: 'your pull requests, back with you', color: 'orange' },
  { key: 'questions', title: 'Yours: questions from agents', short: 'Questions', hint: 'an agent waits for your answer', color: 'yellow' },
  { key: 'decisions', title: 'Yours: decisions', short: 'Decisions', hint: 'cards, releases, and work that needs a choice',
    color: 'grape' },
  { key: 'team', title: 'Your team: nobody has taken these', short: 'Your team', hint: 'anyone in the team can', color: 'indigo' },
  { key: 'machines', title: 'Stuck or failed machines and jobs', short: 'Machines', hint: 'sessions, runners, messages and scheduled jobs',
    color: 'red' },
  { key: 'info', title: 'Good to know', short: 'Good to know', hint: 'nothing to do', color: 'gray' },
]

export const isNeedCategory = (value: string | null): value is NeedCategory => NEED_CATEGORIES.some((c) => c.key === value)

export interface NeedOption {
  id: string
  label: string
}

export type Need =
  | { id: string; category: NeedCategory; since: string; late: boolean; type: 'item'; item: NeedsMeItemDto }
  | { id: string; category: NeedCategory; since: string; late: boolean; type: 'machine'; item: AttentionItemDto }
  | { id: string; category: NeedCategory; since: string; late: boolean; type: 'note'; item: InboxItemDto }

/** Machine conditions that end with a person choosing something, not repairing something. */
const MACHINE_DECISIONS: ReadonlySet<AttentionKind> = new Set<AttentionKind>([
  'BlockedQuestion', 'CardNeedsDecision', 'StandingContinuityDecision', 'CeilingHold', 'RoutingExhausted', 'ProviderInputWait',
    'ImportedIssueNeedsReview',
  'CardPublicationReview',
])
const MACHINE_INFO: ReadonlySet<AttentionKind> = new Set<AttentionKind>([
  'RecentFailure', 'DelegationCapability', 'HostCleanupSummary', 'LandLegacyUnverified',
])

export function categoryOf(item: NeedsMeItemDto, lens: NeedsMeLens): NeedCategory {
  if (item.kind === 'Shipped' || item.kind === 'JobReport') return 'info'
  if (item.kind === 'JobFailed') return 'machines'
  const free = item.actions.some((a) => a.kind === 'take-gate')
  if (item.audience !== 'me' && (lens === 'me' || free)) return 'team'
  if (item.kind === 'Failure' || item.source === 'MyChange') return 'fixes'
  if (item.kind === 'Question') return 'questions'
  return item.kind === 'Decision' || item.kind === 'Promote' || item.kind === 'Rollback' ? 'decisions' : 'reviews'
}

const machineCategory = (kind: AttentionKind): NeedCategory =>
  MACHINE_INFO.has(kind) ? 'info' : MACHINE_DECISIONS.has(kind) ? 'decisions' : 'machines'

/** Everything in one list, the longest wait first in each category; in `info` the newest first. */
export function needsOf(items: NeedsMeItemDto[], fleet: AttentionItemDto[], notes: InboxItemDto[], lens: NeedsMeLens): Map<NeedCategory,
  Need[]> {
  const all: Need[] = [
    ...items.map((item): Need => ({
      id: item.id, category: categoryOf(item, lens), since: item.since, late: item.slaState === 'Breached', type: 'item', item,
    })),
    ...fleet.map((item, i): Need => ({
      id: item.conditionKey ?? [item.kind, item.taskId, item.cardId, item.sessionId, item.messageId, item.agentId, i].join('|'),
      category: machineCategory(item.kind), since: item.sinceUtc ?? '', late: false, type: 'machine', item,
    })),
    ...notes.map((item): Need => ({ id: `note:${item.id}`, category: 'info', since: item.createdAt, late: false, type: 'note', item })),
  ]
  // A machine row without a start time goes last, not first.
  const at = (need: Need) => need.since || '9999'
  const byCategory = new Map<NeedCategory, Need[]>()
  for (const { key } of NEED_CATEGORIES) {
    const list = all.filter((n) => n.category === key).sort((a, b) => at(a).localeCompare(at(b)))
    byCategory.set(key, key === 'info' ? list.reverse() : list)
  }
  return byCategory
}

const OPTION = /^\s*(?:[-*]\s+)?\(?([A-Ha-h]|[1-9])[.):]\s+(\S.*)$/

/**
 * Splits a question into its words and its options, when it lists them as "A. …" and "B. …" (or 1, 2) on lines of their own. A numbered
 * list counts only after a question: an agent numbers what it did too, and an option's button answers at once. Text the server cut short
 * gets no options, as one may be missing.
 */
export function parseOptions(text: string): { words: string; options: NeedOption[] } {
  if (/…$/m.test(text)) return { words: text, options: [] }
  const lines = text.split('\n')
  const options: NeedOption[] = []
  const words: string[] = []
  for (const line of lines) {
    const m = OPTION.exec(line)
    const id = m?.[1].toUpperCase()
    const next = options.length === 0 ? id === 'A' || (id === '1' && words.some((w) => w.includes('?'))) : id === followerOf(options[options.length - 1].id)
    if (m && id && next) options.push({ id, label: m[2].trim() })
    else words.push(line)
  }
  return options.length < 2 ? { words: text, options: [] } : { words: words.join('\n').replace(/\n{2,}/g, '\n').trim(), options }
}

const followerOf = (id: string) => String.fromCharCode(id.charCodeAt(0) + 1)

/** "12m", "10h", "3d". */
export function waited(since: string, now: number): string {
  if (!since) return ''
  const minutes = Math.max(0, Math.floor((now - Date.parse(since)) / 60_000))
  if (minutes < 60) return `${minutes}m`
  return minutes < 48 * 60 ? `${Math.floor(minutes / 60)}h` : `${Math.floor(minutes / 1440)}d`
}

import type { FindingEventDto, ReviewFindingDto } from '../../../../api/reviewEngine'

/** Optional parts of a finding the server does not send yet. Without them the body is shown whole. */
export type ExplainedFinding = ReviewFindingDto & {
  /** What goes wrong for people. */
  harm?: string | null
  /** What in the code is wrong. */
  fault?: string | null
}

const BOT = 'antiphon[bot]'
const isBot = (e: FindingEventDto) => e.actorLogin === BOT
const DISAGREES = ['FalsePositive', 'ByDesign', 'StandingInstruction']
const disagrees = (e: FindingEventDto) =>
  !isBot(e) && (e.action === 'Dispute' || e.action === 'NotABlocker' || e.action === 'Dismiss'
    || (!!e.intent && DISAGREES.includes(e.intent.outcome)))

export interface TwoSides {
  person: { login: string; name: string | null }
  personSays: FindingEventDto[]
  /** Antiphon's answers since the first objection. */
  botSays: FindingEventDto[]
}

/** Who disagrees with the finding and what each side said, or null when nobody does. */
export function twoSides(f: ReviewFindingDto): TwoSides | null {
  const events = [...f.events].sort((a, b) => Date.parse(a.createdAt) - Date.parse(b.createdAt))
  const first = events.findIndex(disagrees)
  if (first < 0) return null
  const { actorLogin: login, actorDisplayName: name } = events[first]
  return { person: { login, name }, personSays: events.filter(disagrees), botSays: events.slice(first).filter((e) => isBot(e) && !!e.text) }
}

export const isDisputed = (f: ReviewFindingDto) => f.status === 'Disputed' && twoSides(f) !== null

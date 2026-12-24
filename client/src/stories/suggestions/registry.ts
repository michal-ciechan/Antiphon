/** In the order they go live, as the owner agreed: the repairs, then the review page, then the rest. */
const AREAS = ['Bugs', 'Review page', 'Findings and decisions', 'Review list', 'Needs you', 'Cockpit', 'Menu', 'Transcripts', 'Evals'] as const
export type Area = (typeof AREAS)[number]

export interface Suggestion {
  /** Also the id code passes to useSuggestion. Letters, digits and hyphens. */
  id: string
  area: Area
  title: string
  /** What the reviewer asked for, in their words or close to them. */
  asked: string
  /** What is different, one short line each. */
  changed: string[]
  /** Said out loud when it needs work outside the screen, such as data the server does not send yet. */
  needs?: string
  /** The story shown twice: with the suggestion off, then on. More than one when it touches several screens. */
  stories: {
    id: string
    name: string
    phone?: boolean
    height?: number
    /** Another suggestion this screen also needs, turned on with it in After. */
    with?: string
  }[]
  /** Parts people can mark as useful or not in the vote. */
  parts?: string[]
}

const files = import.meta.glob<{ default: Suggestion[] }>('./entries/*.ts', { eager: true })

export const SUGGESTIONS: Suggestion[] = Object.keys(files).sort().flatMap((k) => files[k].default)
  .sort((a, b) => AREAS.indexOf(a.area) - AREAS.indexOf(b.area))
export const suggestion = (id: string) => SUGGESTIONS.find((s) => s.id === id)
export const areas = () => AREAS.filter((a) => SUGGESTIONS.some((s) => s.area === a))

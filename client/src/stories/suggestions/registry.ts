export interface Suggestion {
  /** Also the id code passes to useSuggestion. Letters, digits and hyphens. */
  id: string
  /** Groups the list. Areas are listed in the order of their files in `entries`. */
  area: string
  title: string
  /** What the reviewer asked for, in their words or close to them. */
  asked: string
  /** An agent proposed it; `asked` then gives the reason. */
  proposed?: boolean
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
export const suggestion = (id: string) => SUGGESTIONS.find((s) => s.id === id)
export const areas = () => [...new Set(SUGGESTIONS.map((s) => s.area))]

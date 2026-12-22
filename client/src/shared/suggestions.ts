import { createContext, useContext } from 'react'

/**
 * UI changes waiting for approval. Each has an id, and code asks `useSuggestion(id)` which version to show.
 *
 * In the app nothing provides the context, so every suggestion is off and people see today's version. Storybook turns them on to show
 * before and after (src/stories/suggestions). Approving one means deleting the old branch and the check; rejecting one, the new branch.
 */
export type SuggestionSet = 'all' | ReadonlySet<string>

export const SuggestionContext = createContext<SuggestionSet>(new Set())

export function useSuggestion(id: string): boolean {
  const on = useContext(SuggestionContext)
  return on === 'all' || on.has(id)
}

/** Reads Storybook's `suggest` global: `off`, `all`, or ids separated by spaces. */
export function parseSuggestions(value: unknown): SuggestionSet {
  if (value === 'all') return 'all'
  if (typeof value !== 'string' || value === 'off') return new Set()
  return new Set(value.split(/[\s+]+/).filter(Boolean))
}

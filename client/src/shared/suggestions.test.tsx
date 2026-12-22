import { renderHook } from '@testing-library/react'
import type { ReactNode } from 'react'
import { describe, expect, it } from 'vitest'
import { SuggestionContext, parseSuggestions, useSuggestion } from './suggestions'

const read = (value?: unknown) =>
  renderHook(() => [useSuggestion('one'), useSuggestion('two')], {
    wrapper: ({ children }: { children: ReactNode }) =>
      value === undefined ? children : <SuggestionContext.Provider value={parseSuggestions(value)}>{children}</SuggestionContext.Provider>,
  }).result.current

describe('useSuggestion', () => {
  it('is off everywhere in the app, where nothing provides a set', () => {
    expect(read()).toEqual([false, false])
  })

  it('turns on exactly the ids that are named, or all', () => {
    expect(read('off')).toEqual([false, false])
    expect(read('two')).toEqual([false, true])
    expect(read('two one')).toEqual([true, true])
    expect(read('all')).toEqual([true, true])
  })
})

import { describe, expect, test } from 'vitest'
import { deckPromptLine, type DeckStory } from './deckApi'

const story = (prompts: DeckStory['prompts']): DeckStory => ({
  version: 1,
  pr: { host: 'GitHub', repo: 'acme/widgets', number: 7, title: 't', baseSha: 'a', headSha: 'b', chips: [] },
  slides: [],
  prompts,
})

describe('deck prompt layers (GitHub #220)', () => {
  test('names the version and the layer, and calls the org layer company', () => {
    const line = deckPromptLine(story({
      version: 'v1-reviewer-abcdefabcdef',
      parts: [
        { part: 'style', file: 'prompts/pr-deck/style.md', layer: 'org acme@0123456789ab', layerKind: 'org', hash: 'aa', patched: false },
        { part: 'slide', file: 'prompts/pr-deck/slide-reviewer.md', layer: 'repo@abcdefabcdef', layerKind: 'repo', hash: 'bb', patched: true },
      ],
    }))
    expect(line).toBe(
      'Deck prompt v1-reviewer-abcdefabcdef: style from company (org acme@0123456789ab); slide from repo (repo@abcdefabcdef), patched',
    )
  })

  test('a deck with no prompt stamp has no line', () => {
    expect(deckPromptLine(story(null))).toBeNull()
    expect(deckPromptLine(story({ version: 'v1', parts: [] }))).toBeNull()
  })
})

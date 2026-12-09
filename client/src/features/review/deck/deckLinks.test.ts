import { describe, expect, test } from 'vitest'
import { movedMembers, parsePrList, type DeckFile, type DeckPr, type DeckSummary } from './deckApi'
import { deckFileKey, deckRefUrl } from './deckLinks'

const pr = (repo: string, number: number, headSha: string): DeckPr => ({
  host: 'GitHub', repo, number, title: 't', baseSha: 'a', headSha, url: `https://github.example/${repo}/pull/${number}`, chips: [],
})
const file = (repo: string, path: string, anchor: string): DeckFile => ({ path, status: 'modified', additions: 1, deletions: 0, anchor, kind: 'production', repo })

describe('deck links over several pull requests (GitHub #219)', () => {
  test('a reference with a repo resolves in that repo, at its pinned head', () => {
    const api = pr('acme/api', 12, 'b'.repeat(40))
    const web = pr('acme/web', 34, 'c'.repeat(40))
    const files = new Map([
      [deckFileKey('src/Retry.cs', 'acme/api'), file('acme/api', 'src/Retry.cs', 'diff-api')],
      [deckFileKey('src/Retry.cs', 'acme/web'), file('acme/web', 'src/Retry.cs', 'diff-web')],
    ])
    expect(deckRefUrl(api, files, { path: 'src/Retry.cs', line: 7, inDiff: true, repo: 'acme/web' }, [api, web])).toBe(
      'https://github.example/acme/web/pull/34/files#diff-webR7',
    )
    expect(deckRefUrl(api, files, { path: 'src/Retry.cs', line: 3, inDiff: false, repo: 'acme/web' }, [api, web])).toBe(
      `https://github.example/acme/web/blob/${'c'.repeat(40)}/src/Retry.cs#L3`,
    )
    expect(deckRefUrl(api, files, { path: 'src/Retry.cs', line: 7, inDiff: true, repo: 'acme/api' }, [api, web])).toBe(
      'https://github.example/acme/api/pull/12/files#diff-apiR7',
    )
  })

  test('PR lists split on commas and spaces, and moved members name their old and new heads', () => {
    expect(parsePrList('acme/api#12, #7\nhttps://x/acme/web/pull/3')).toEqual(['acme/api#12', '#7', 'https://x/acme/web/pull/3'])
    const deck = {
      members: [
        { repo: 'acme/api', prNumber: 12, title: 't', headSha: 'e'.repeat(40), currentHeadSha: 'f'.repeat(40), moved: true },
        { repo: 'acme/web', prNumber: 34, title: 't', headSha: 'c'.repeat(40), currentHeadSha: 'c'.repeat(40), moved: false },
      ],
    } as unknown as DeckSummary
    expect(movedMembers(deck)).toEqual(['acme/api#12 eeeeeee → fffffff'])
  })
})

import { describe, expect, it } from 'vitest'
import { linkifyPrRefs, prLabel, prMarkdown, prPlainText, prStateOf, prUrlParts } from './prLinks'

const url = 'https://github.com/acme/api/pull/7'

describe('GH286 PR reference helpers', () => {
  it('GH286_labels_text_and_markdown_carry_the_reference_and_its_link', () => {
    expect(prLabel('acme/api', 7)).toBe('api#7')
    expect(prLabel('acme/api', 7, false)).toBe('acme/api#7')
    expect(prLabel('acme/api', null)).toBe('api')
    expect(prPlainText('acme/api', 7, url)).toBe(`acme/api#7 (${url})`)
    expect(prPlainText('acme/api', 7, null)).toBe('acme/api#7')
    expect(prMarkdown('acme/api', 7, url)).toBe(`[acme/api#7](${url})`)
    expect(prStateOf('Merged', false)).toBe('merged')
    expect(prStateOf('AtGate', true)).toBe('draft')
    expect(prUrlParts('https://ghe.acme.io/team/web/pull/12')).toEqual({ origin: 'https://ghe.acme.io', repoWeb: 'https://ghe.acme.io/team/web' })
    expect(prUrlParts('https://example.com/not-a-pr')).toBeNull()
  })

  it('GH286_linkifies_repo_and_bare_references_against_the_current_pull_request_and_leaves_code_and_links_alone', () => {
    const body = [
      'Same bug as #12 and acme/web#3 (see #4).',
      'Not these: `#5`, [#6](https://x.test/6), https://github.com/acme/api/pull/8#issuecomment-1, a#9, &#10;',
      '```',
      'fixes #11',
      '```',
      '# Heading',
    ].join('\n')
    expect(linkifyPrRefs(body, url)).toBe(
      [
        'Same bug as [#12](https://github.com/acme/api/pull/12) and [acme/web#3](https://github.com/acme/web/pull/3) (see [#4](https://github.com/acme/api/pull/4)).',
        'Not these: `#5`, [#6](https://x.test/6), https://github.com/acme/api/pull/8#issuecomment-1, a#9, &#10;',
        '```',
        'fixes #11',
        '```',
        '# Heading',
      ].join('\n'),
    )
    expect(linkifyPrRefs('see #12', null)).toBe('see #12')
  })
})

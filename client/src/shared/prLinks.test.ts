import { describe, expect, it } from 'vitest'
import { checkedPrUrl, linkifyPrRefs, prLabel, prMarkdown, prPlainText, prStateOf, prUrlParts } from './prLinks'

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

// CARD-2537: a given PR URL is a link only when it is https and its path names this repo and pull request; else github.com or none.
const GITHUB_612 = 'https://github.com/lumen/payments-api/pull/612'
const REPO = 'lumen/payments-api'

describe('CARD-2537 checked PR URL', () => {
  it('C2537_http_and_javascript_urls_are_rebuilt_on_github', () => {
    expect(checkedPrUrl(REPO, 612, 'http://ghe.example.com/lumen/payments-api/pull/612')).toBe(GITHUB_612)
    expect(checkedPrUrl(REPO, 612, 'javascript:alert(1)//lumen/payments-api/pull/612')).toBe(GITHUB_612)
    expect(prUrlParts('http://ghe.acme.io/team/web/pull/12')).toBeNull()
    expect(prUrlParts('javascript:alert(1)//team/web/pull/12')).toBeNull()
    expect(linkifyPrRefs('see #4', 'http://evil.example/team/web/pull/12')).toBe('see #4')
  })

  it('C2537_a_url_whose_path_is_not_this_repo_and_number_is_rebuilt', () => {
    expect(checkedPrUrl(REPO, 612, 'https://evil.example/x')).toBe(GITHUB_612)
    expect(checkedPrUrl(REPO, 612, 'https://ghe.example.com/lumen/other-api/pull/612')).toBe(GITHUB_612)
    expect(checkedPrUrl(REPO, 612, 'https://ghe.example.com/lumen/payments-api/pull/613')).toBe(GITHUB_612)
    expect(checkedPrUrl(REPO, 612, 'https://ghe.example.com/x/lumen/payments-api/pull/612')).toBe(GITHUB_612)
    expect(checkedPrUrl(REPO, 612, 'https://ghe.example.com/lumen/payments-api/pull/612/files')).toBe(GITHUB_612)
    expect(checkedPrUrl(REPO, 612, 'not a url')).toBe(GITHUB_612)
    expect(prUrlParts('https://ghe.acme.io/x/team/web/pull/12')).toBeNull()
  })

  it('C2537_a_matching_enterprise_url_is_kept_case_insensitively_and_rebuilt_from_its_parts', () => {
    expect(checkedPrUrl(REPO, 612, 'https://user:pw@GHE.example.com/Lumen/Payments-API/pull/612/?x=1#y'))
      .toBe('https://ghe.example.com/Lumen/Payments-API/pull/612')
    expect(prUrlParts('https://user:pw@ghe.acme.io/team/web/pull/12?x=1#y')).toEqual({ origin: 'https://ghe.acme.io', repoWeb: 'https://ghe.acme.io/team/web' })
  })

  it('C2537_an_ownerless_repo_is_never_rebuilt_and_no_url_stays_none', () => {
    expect(checkedPrUrl('payments-api', 612, 'https://evil.example/x')).toBeNull()
    expect(checkedPrUrl('payments-api', 612, 'https://ghe.example.com/lumen/payments-api/pull/612')).toBe('https://ghe.example.com/lumen/payments-api/pull/612')
    // A reference whose repo is not known (the card context panel) takes a well-formed https pull request URL of its number.
    expect(checkedPrUrl('', 612, 'https://ghe.example.com/lumen/payments-api/pull/612')).toBe('https://ghe.example.com/lumen/payments-api/pull/612')
    expect(checkedPrUrl('', 612, 'http://ghe.example.com/lumen/payments-api/pull/612')).toBeNull()
    // Without a number an unknown repo accepts no URL (it would otherwise take any https URL of two segments).
    expect(checkedPrUrl('', null, 'https://evil.example/any/where')).toBeNull()
    expect(checkedPrUrl('', undefined, 'https://ghe.example.com/lumen/payments-api/pull/612')).toBeNull()
    expect(checkedPrUrl(REPO, 612, null)).toBeNull()
    expect(checkedPrUrl(REPO, 612, '')).toBeNull()
  })

  it('C2537_without_a_number_the_repo_root_takes_the_same_rule', () => {
    expect(checkedPrUrl(REPO, null, 'https://ghe.example.com/lumen/payments-api/compare/a...b?x=1')).toBe('https://ghe.example.com/lumen/payments-api/compare/a...b')
    expect(checkedPrUrl(REPO, null, 'http://evil.example/lumen/payments-api')).toBe('https://github.com/lumen/payments-api')
    expect(checkedPrUrl(REPO, null, 'https://evil.example/other/repo')).toBe('https://github.com/lumen/payments-api')
  })
})

import { describe, expect, it } from 'vitest'
import { renderWithProviders, screen } from '../../../test/utils'
import { EvalCasePull } from './EvalCasePull'

// CARD-2537 D-4: a commit pair's compare link uses a given URL only when it is https and inside this repo; any other becomes the repo's page.
describe('CARD-2537 eval case compare link', () => {
  const pair = { repo: 'acme/api', prNumber: null, baseSha: 'abc1234aaaa', headSha: 'def5678bbbb' }

  it('links a compare URL of this repo as given', () => {
    renderWithProviders(<EvalCasePull pull={{ ...pair, url: 'https://github.com/acme/api/compare/abc1234aaaa...def5678bbbb' }} />)
    expect(screen.getByTestId('eval-case-compare')).toHaveAttribute('href', 'https://github.com/acme/api/compare/abc1234aaaa...def5678bbbb')
  })

  it.each([
    ['an http URL', 'http://evil.example/x'],
    ['a javascript: URL', 'javascript:alert(1)'],
    ['another repo', 'https://github.com/evil/api/compare/abc...def'],
  ])('never links %s', (_name, url) => {
    renderWithProviders(<EvalCasePull pull={{ ...pair, url }} />)
    const link = screen.getByTestId('eval-case-compare')
    expect(link).toHaveTextContent('acme/api abc1234...def5678')
    expect(link).toHaveAttribute('href', 'https://github.com/acme/api')
  })

  it('shows the range as text when the repo has no owner and the URL does not count', () => {
    renderWithProviders(<EvalCasePull pull={{ ...pair, repo: 'api', url: 'http://evil.example/x' }} />)
    expect(screen.getByTestId('eval-case-compare')).not.toHaveAttribute('href')
  })
})

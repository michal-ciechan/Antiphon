import { describe, expect, test } from 'vitest'
import { renderWithProviders, screen } from '../../../test/utils'
import { PrTable } from './DeckBlocks'
import type { DeckPrRow } from './deckApi'

const row = (url: string | null): DeckPrRow => ({ repo: 'acme/api', number: 12, title: 'Retry', url, risk: 'low', tests: 'ok', testsTone: 'ok' })

describe('the deck PR table links only a checked PR URL (CARD-2537 D-1)', () => {
  test.each([
    ['an http: URL', 'http://evil.example/x'],
    ['another repo', 'https://evil.example/other/pull/9'],
    ['a javascript: URL', 'javascript:alert(1)//'],
  ])('%s becomes the github.com PR of the row', (_name, url) => {
    renderWithProviders(<PrTable rows={[row(url)]} />)
    expect(screen.getByRole('link', { name: 'acme/api#12' })).toHaveAttribute('href', 'https://github.com/acme/api/pull/12')
  })

  test('a matching https URL keeps its host', () => {
    renderWithProviders(<PrTable rows={[row('https://ghe.example/acme/api/pull/12?x=1')]} />)
    expect(screen.getByRole('link', { name: 'acme/api#12' })).toHaveAttribute('href', 'https://ghe.example/acme/api/pull/12')
  })

  test('no URL gives no link', () => {
    renderWithProviders(<PrTable rows={[row(null)]} />)
    expect(screen.queryByRole('link')).toBeNull()
    expect(screen.getByTestId('deck-pr-row')).toHaveTextContent('acme/api#12')
  })
})

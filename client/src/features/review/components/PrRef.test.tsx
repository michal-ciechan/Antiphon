import { readFileSync } from 'node:fs'
import path from 'node:path'
import { fileURLToPath } from 'node:url'
import { describe, expect, it, vi } from 'vitest'
import { renderWithProviders, screen, userEvent, within } from '../../../test/utils'
import { PrRef } from './PrRef'
import { prRefPlain, prUrlOf, type PrRefTarget } from './prLinks'

// GitHub #286: one shared PrRef component, so every `repo#number` is a link to its pull request with a hover card.
const PR: PrRefTarget = {
  repo: 'lumen/payments-api',
  prNumber: 612,
  url: 'https://ghe.example.com/lumen/payments-api/pull/612',
  host: 'GitHub',
  title: 'Batch the ledger writes',
  authorLogin: 'hmartin',
  baseRef: 'main',
  headRef: 'feat/ledger-batch',
  baseSha: 'a'.repeat(40),
  headSha: 'b'.repeat(40),
}

describe('GH286 PrRef link', () => {
  it('GH286_links_repo_number_to_the_subject_url_in_a_new_tab', () => {
    renderWithProviders(<PrRef pr={PR} />)
    const link = screen.getByRole('link', { name: 'payments-api#612' })
    expect(link).toHaveAttribute('href', 'https://ghe.example.com/lumen/payments-api/pull/612')
    expect(link).toHaveAttribute('target', '_blank')
    expect(link.getAttribute('rel')).toContain('noreferrer')
  })

  it('GH286_full_shows_owner_and_repo', () => {
    renderWithProviders(<PrRef pr={PR} full />)
    expect(screen.getByRole('link', { name: 'lumen/payments-api#612' })).toBeInTheDocument()
  })

  it('GH286_github_subject_without_url_links_to_the_derived_pull_request', () => {
    expect(prUrlOf({ repo: 'lumen/payments-api', prNumber: 7 })).toBe('https://github.com/lumen/payments-api/pull/7')
    expect(prUrlOf({ repo: 'lumen/payments-api', prNumber: 7, host: 'GitHub' })).toBe('https://github.com/lumen/payments-api/pull/7')
  })

  it('GH286_local_or_ownerless_subject_has_no_link', () => {
    expect(prUrlOf({ repo: 'lumen/payments-api', prNumber: 7, host: 'Local' })).toBeNull()
    expect(prUrlOf({ repo: 'payments-api', prNumber: 7 })).toBeNull()
    renderWithProviders(<PrRef pr={{ repo: 'antiphon', prNumber: null, host: 'Local', baseSha: 'a'.repeat(40), headSha: 'b'.repeat(40) }} />)
    expect(screen.queryByRole('link')).not.toBeInTheDocument()
    expect(screen.getByText('antiphon aaaaaaa..bbbbbbb')).toBeInTheDocument()
  })

  it('GH286_pinned_commit_pair_without_a_pr_links_to_the_compare_view', () => {
    const pinned: PrRefTarget = { repo: 'lumen/payments-api', prNumber: null, host: 'GitHub', baseSha: 'a'.repeat(40), headSha: 'b'.repeat(40) }
    expect(prUrlOf(pinned)).toBe(`https://github.com/lumen/payments-api/compare/${'a'.repeat(40)}...${'b'.repeat(40)}`)
    renderWithProviders(<PrRef pr={pinned} />)
    expect(screen.getByRole('link', { name: 'payments-api aaaaaaa..bbbbbbb' })).toHaveAttribute(
      'href',
      `https://github.com/lumen/payments-api/compare/${'a'.repeat(40)}...${'b'.repeat(40)}`,
    )
  })

  it('GH286_clicking_the_reference_does_not_trigger_the_row_click', async () => {
    const rowClick = vi.fn()
    renderWithProviders(
      <div onClick={rowClick}>
        <PrRef pr={PR} />
      </div>,
    )
    const link = screen.getByRole('link', { name: 'payments-api#612' })
    link.addEventListener('click', (e) => e.preventDefault())
    await userEvent.setup().click(link)
    expect(rowClick).not.toHaveBeenCalled()
  })

  it('GH286_hover_card_shows_title_author_state_base_head_and_the_run_link', async () => {
    renderWithProviders(<PrRef pr={PR} runId="run-612" status="Merged" />)
    await userEvent.setup().hover(screen.getByRole('link', { name: 'payments-api#612' }))
    const card = await screen.findByTestId('pr-ref-card')
    expect(card).toHaveTextContent('Batch the ledger writes')
    expect(card).toHaveTextContent('@hmartin')
    expect(within(card).getByTestId('pr-ref-state')).toHaveTextContent('merged')
    expect(card).toHaveTextContent('main ← feat/ledger-batch')
    expect(within(card).getByRole('link', { name: /review run/i })).toHaveAttribute('href', '/reviews/run-612')
  })

  it('GH286_hover_card_state_is_draft_open_or_closed', async () => {
    const user = userEvent.setup()
    const draft = renderWithProviders(<PrRef pr={{ ...PR, isDraft: true }} status="AtGate" />)
    await user.hover(screen.getByRole('link', { name: 'payments-api#612' }))
    expect(await screen.findByTestId('pr-ref-state')).toHaveTextContent('draft')
    draft.unmount()
    const open = renderWithProviders(<PrRef pr={PR} status="AtGate" />)
    await user.hover(screen.getByRole('link', { name: 'payments-api#612' }))
    expect(await screen.findByTestId('pr-ref-state')).toHaveTextContent('open')
    open.unmount()
    renderWithProviders(<PrRef pr={PR} status="Closed" />)
    await user.hover(screen.getByRole('link', { name: 'payments-api#612' }))
    expect(await screen.findByTestId('pr-ref-state')).toHaveTextContent('closed')
  })

  it('GH286_plain_text_carries_the_full_url_next_to_the_reference', () => {
    expect(prRefPlain(PR)).toBe('payments-api#612 (https://ghe.example.com/lumen/payments-api/pull/612)')
    expect(prRefPlain({ repo: 'payments-api', prNumber: 7 })).toBe('payments-api#7')
  })
})

// CARD-2520 Review 5f88ef92 D-1: the stored subject URL is a link only when it is https and names this repo and pull request.
const GITHUB_612 = 'https://github.com/lumen/payments-api/pull/612'
const COMPARE = `compare/${'a'.repeat(40)}...${'b'.repeat(40)}`

describe('GH286 stored URL check', () => {
  it('GH286_D1_http_url_is_rebuilt_on_github', () => {
    const pr = { ...PR, url: 'http://ghe.example.com/lumen/payments-api/pull/612' }
    expect(prUrlOf(pr)).toBe(GITHUB_612)
    renderWithProviders(<PrRef pr={pr} />)
    expect(screen.getByRole('link', { name: 'payments-api#612' })).toHaveAttribute('href', GITHUB_612)
  })

  it('GH286_D1_javascript_url_is_rebuilt_on_github', () => {
    const pr = { ...PR, url: 'javascript:alert(1)//lumen/payments-api/pull/612' }
    expect(prUrlOf(pr)).toBe(GITHUB_612)
    expect(prRefPlain(pr)).toBe(`payments-api#612 (${GITHUB_612})`)
    renderWithProviders(<PrRef pr={pr} />)
    expect(screen.getByRole('link', { name: 'payments-api#612' })).toHaveAttribute('href', GITHUB_612)
  })

  it('GH286_D1_url_whose_path_is_not_this_repo_and_number_is_rebuilt', () => {
    expect(prUrlOf({ ...PR, url: 'https://evil.example/x' })).toBe(GITHUB_612)
    expect(prUrlOf({ ...PR, url: 'https://ghe.example.com/lumen/other-api/pull/612' })).toBe(GITHUB_612)
    expect(prUrlOf({ ...PR, url: 'https://ghe.example.com/lumen/payments-api/pull/613' })).toBe(GITHUB_612)
    expect(prUrlOf({ ...PR, url: 'https://ghe.example.com/x/lumen/payments-api/pull/612' })).toBe(GITHUB_612)
    expect(prUrlOf({ ...PR, url: 'not a url' })).toBe(GITHUB_612)
    expect(prUrlOf({ repo: 'payments-api', prNumber: 612, url: 'https://evil.example/x' })).toBeNull()
  })

  it('GH286_D1_matching_enterprise_url_is_kept_case_insensitively', () => {
    expect(prUrlOf({ ...PR, url: 'https://GHE.example.com/Lumen/Payments-API/pull/612' })).toBe('https://ghe.example.com/Lumen/Payments-API/pull/612')
    expect(prUrlOf({ ...PR, url: 'https://ghe.example.com/lumen/payments-api/pull/612/' })).toBe('https://ghe.example.com/lumen/payments-api/pull/612')
  })

  it('GH286_D1_compare_root_takes_only_a_checked_url', () => {
    const pinned: PrRefTarget = { repo: 'lumen/payments-api', prNumber: null, host: 'GitHub', baseSha: 'a'.repeat(40), headSha: 'b'.repeat(40) }
    expect(prUrlOf({ ...pinned, url: `https://ghe.example.com/lumen/payments-api/${COMPARE}` })).toBe(`https://ghe.example.com/lumen/payments-api/${COMPARE}`)
    expect(prUrlOf({ ...pinned, url: 'http://evil.example/lumen/payments-api' })).toBe(`https://github.com/lumen/payments-api/${COMPARE}`)
    expect(prUrlOf({ ...pinned, url: 'javascript:alert(1)' })).toBe(`https://github.com/lumen/payments-api/${COMPARE}`)
    expect(prUrlOf({ ...pinned, url: `https://evil.example/other/repo/${COMPARE}` })).toBe(`https://github.com/lumen/payments-api/${COMPARE}`)
  })
})

// CARD-2520 Review 5f88ef92 D-3 (PC-8): a click on the hover card's run link never reaches the row the reference sits in.
describe('GH286 hover card click isolation', () => {
  it('GH286_hover_card_run_link_click_does_not_trigger_the_row_click', async () => {
    const rowClick = vi.fn()
    const user = userEvent.setup()
    renderWithProviders(
      <div onClick={rowClick}>
        <PrRef pr={PR} runId="run-612" />
      </div>,
    )
    await user.hover(screen.getByRole('link', { name: 'payments-api#612' }))
    const card = await screen.findByTestId('pr-ref-card')
    const runLink = within(card).getByRole('link', { name: 'Open the review run' })
    runLink.addEventListener('click', (e) => e.preventDefault())
    await user.click(runLink)
    expect(rowClick).not.toHaveBeenCalled()
  })
})

// GitHub #286 acceptance: a grep-style check that the converted surfaces render no plain `repo#number` text.
const SURFACES = [
  'ReviewQueuePage.tsx',
  'runs/RunsTable.tsx',
  'runs/RunSections.tsx',
  'runs/RunsBoard.tsx',
  'run/RunHeader.tsx',
  'run/GatePanel.tsx',
  'ExecutionTranscriptPage.tsx',
  'deck/DeckShell.tsx',
  'deck/DeckTab.tsx',
]
const PLAIN_PATTERNS: [string, RegExp][] = [
  ['prRef(...) as JSX text', /(?<!\$)\{prRef\(/],
  ['#{...prNumber} JSX text', /#\{[\w.?]*(prNumber|pr\.number)\}/],
  ['#${...prNumber} template text', /#\$\{[\w.?]*(prNumber|pr\.number)( \?\? '')?\}/],
]
/** Lines that build lookup keys, never shown: a React key, and the deck's set of moved members matched against its PR table. */
const NOT_DISPLAYED = /\bkey=\{|moved: new Set\(/

describe('GH286 no plain repo#number left on the converted surfaces', () => {
  it.each(SURFACES)('GH286_surface_%s_uses_PrRef', (file) => {
    const source = readFileSync(path.join(path.dirname(fileURLToPath(import.meta.url)), '..', file), 'utf8')
      .split(/\r?\n/)
      .filter((line) => !NOT_DISPLAYED.test(line))
      .join('\n')
    const hits = PLAIN_PATTERNS.filter(([, re]) => re.test(source)).map(([name]) => name)
    expect(hits, `${file} still renders a plain repo#number`).toEqual([])
  })
})

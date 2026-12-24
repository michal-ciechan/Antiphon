import { useState } from 'react'
import { describe, expect, it, vi } from 'vitest'
import type { FindingStatus, ReviewFindingDto } from '../../../../api/reviewEngine'
import { renderWithProviders, screen, userEvent } from '../../../../test/utils'
import { createSeed } from '../../fake/seed'
import { CodeHostThreadLink } from '../../components/CodeHostThreadLink'
import { FindingDetail } from './FindingDetail'
import { FindingList } from './FindingList'
import { groupByMeaning } from './meaningGroups'

// GitHub #364: a small code-host icon on every finding (list row and detail) linking to its PR thread.
const now = Date.parse('2026-12-21T12:00:00Z')
const seed = createSeed(now)
const run = seed.runs.find((r) => r.subject.host === 'GitHub')!
const base = seed.findings.find((f) => f.runId === run.id)!
const inline = 'https://github.com/acme/app/pull/12#discussion_r4100037'
const summary = 'https://github.com/acme/app/pull/12#pullrequestreview-998'

function finding(key: string, status: FindingStatus, externalThreadUrl: string | null, posted = true): ReviewFindingDto {
  return { ...base, id: `id-${key}`, key, status, externalThreadUrl, posted, syncState: 'Synced' }
}

function SelectableList({ findings, onSelect }: { findings: ReviewFindingDto[]; onSelect: (id: string) => void }) {
  const [selected, setSelected] = useState<string | null>(findings[0].id)
  return (
    <FindingList
      {...groupByMeaning(findings)}
      selectedId={selected}
      drafts={{}}
      rulings={{}}
      role="reader"
      onRule={() => {}}
      onDraft={() => {}}
      host="GitHub"
      onSelect={(id) => {
        onSelect(id)
        setSelected(id)
      }}
    />
  )
}

function renderDetail(f: ReviewFindingDto) {
  return renderWithProviders(
    <FindingDetail
      finding={f}
      subject={run.subject}
      draft={undefined}
      onDraft={() => {}}
      actorName="A Smith"
      isAuthor={false}
      now={now}
    />,
  )
}

function expectThreadLink(link: HTMLElement, href: string) {
  expect(link).toHaveAttribute('href', href)
  expect(link).toHaveAttribute('target', '_blank')
  expect(link).toHaveAttribute('rel', 'noreferrer')
  expect(link).toHaveAccessibleName('Open thread on GitHub')
}

describe('CodeHostThreadLink (GitHub #364)', () => {
  it('links every list row with a thread, in every group, and none without one', async () => {
    const findings = [
      finding('F1', 'Open', inline),
      finding('F2', 'Fixed', inline),
      finding('F3', 'Accepted', summary),
      finding('F4', 'Outdated', inline),
      finding('F5', 'Open', null, false),
    ]
    renderWithProviders(<SelectableList findings={findings} onSelect={() => {}} />)
    await userEvent.click(screen.getByTestId('finding-group-done'))

    expectThreadLink(screen.getByTestId('review-finding-F1-thread'), inline)
    expectThreadLink(screen.getByTestId('review-finding-F2-thread'), inline)
    expectThreadLink(screen.getByTestId('review-finding-F3-thread'), summary)
    expectThreadLink(screen.getByTestId('review-finding-F4-thread'), inline)
    expect(screen.getByTestId('review-finding-F5')).toBeInTheDocument()
    expect(screen.queryByTestId('review-finding-F5-thread')).toBeNull()
  })

  it('opens the thread from a row without selecting that row', async () => {
    const onSelect = vi.fn()
    const findings = [finding('F1', 'Open', inline), finding('F2', 'Open', inline)]
    renderWithProviders(<SelectableList findings={findings} onSelect={onSelect} />)
    expect(screen.getByTestId('review-finding-F1')).toHaveAttribute('aria-current', 'true')

    await userEvent.click(screen.getByTestId('review-finding-F2-thread'))
    expect(onSelect).not.toHaveBeenCalled()
    expect(screen.getByTestId('review-finding-F1')).toHaveAttribute('aria-current', 'true')
    expect(screen.getByTestId('review-finding-F2')).toHaveAttribute('aria-current', 'false')

    // the row itself still selects
    await userEvent.click(screen.getByTestId('review-finding-F2'))
    expect(onSelect).toHaveBeenCalledWith('id-F2')
  })

  it('shows the same link in the finding detail', () => {
    renderDetail(finding('F1', 'Open', inline))
    expectThreadLink(screen.getByTestId('finding-F1-thread'), inline)
  })

  it('shows no link in the detail of a finding never posted', () => {
    renderDetail(finding('F1', 'Open', null, false))
    expect(screen.queryByTestId('finding-F1-thread')).toBeNull()
    expect(screen.queryByRole('link', { name: /open thread/i })).toBeNull()
  })

  it('names the target in its tooltip: inline thread or review summary', async () => {
    const { unmount } = renderWithProviders(<CodeHostThreadLink url={summary} host="GitHub" testId="t" />)
    await userEvent.hover(screen.getByTestId('t'))
    expect(await screen.findByText('Review summary')).toBeInTheDocument()
    unmount()
    renderWithProviders(<CodeHostThreadLink url={inline} testId="t" />)
    await userEvent.hover(screen.getByTestId('t'))
    expect(await screen.findByText('Inline thread')).toBeInTheDocument()
  })

  it('takes the host from the URL when no host is given, with a generic label for other hosts', () => {
    const { unmount } = renderWithProviders(<CodeHostThreadLink url={inline} testId="t" />)
    expect(screen.getByTestId('t')).toHaveAccessibleName('Open thread on GitHub')
    unmount()
    renderWithProviders(<CodeHostThreadLink url="https://gitlab.example.com/a/b/-/merge_requests/3#note_7" testId="t" />)
    expect(screen.getByTestId('t')).toHaveAccessibleName('Open thread on gitlab.example.com')
  })
})

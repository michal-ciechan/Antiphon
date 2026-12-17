import { beforeEach, describe, expect, test, vi } from 'vitest'
import { renderWithProviders, screen, userEvent } from '../../../../test/utils'
import { ReviewDownloadMenu } from './ReviewDownloadMenu'
import { reviewDownloadUrl } from './reviewDownload'

beforeEach(() => localStorage.removeItem('antiphon.review.download.include'))

describe('reviewDownloadUrl', () => {
  test('an empty target is the whole run, and include is left out when everything is picked', () => {
    expect(reviewDownloadUrl('run 1', {})).toBe('/api/review-runs/run%201/artifacts.zip')
  })

  test('executions and steps repeat, iteration and item narrow, include keeps the listed order', () => {
    expect(reviewDownloadUrl('r', { executions: ['e1', 'e2'] }, ['trace', 'inputs']))
      .toBe('/api/review-runs/r/artifacts.zip?execution=e1&execution=e2&include=inputs%2Ctrace')
    expect(reviewDownloadUrl('r', { nodes: ['reviewer'], item: 'security', iteration: 2 }))
      .toBe('/api/review-runs/r/artifacts.zip?node=reviewer&iteration=2&item=security')
    expect(reviewDownloadUrl('r', { nodes: ['reviewer'], item: null })).toBe('/api/review-runs/r/artifacts.zip?node=reviewer')
  })
})

describe('ReviewDownloadMenu', () => {
  test('picks what goes in the zip, can clear and select all, and remembers the choice', async () => {
    const user = userEvent.setup()
    const { unmount } = renderWithProviders(
      <ReviewDownloadMenu runId="r" target={{ executions: ['e1'] }} label="reviewer · security" testId="menu" />)

    await user.click(screen.getByRole('button', { name: 'Download reviewer · security' }))
    expect(screen.getByRole('group', { name: 'What to download for reviewer · security' })).toBeInTheDocument()
    expect(screen.getByRole('link', { name: 'Download zip' })).toHaveAttribute('href', '/api/review-runs/r/artifacts.zip?execution=e1')

    await user.click(screen.getByRole('checkbox', { name: /^Transcripts/ }))
    await user.click(screen.getByRole('checkbox', { name: /^Trace/ }))
    expect(screen.getByRole('link', { name: 'Download zip' }))
      .toHaveAttribute('href', '/api/review-runs/r/artifacts.zip?execution=e1&include=inputs%2Coutputs%2Cdecisions')

    await user.click(screen.getByRole('button', { name: 'Select all' }))
    await user.click(screen.getByRole('button', { name: 'Clear' }))
    expect(screen.queryByRole('link', { name: 'Download zip' })).not.toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Download zip' })).toBeDisabled()

    await user.click(screen.getByRole('checkbox', { name: /^Decisions and logic/ }))
    unmount()

    renderWithProviders(<ReviewDownloadMenu runId="r" target={{}} label="the whole run" variant="button" buttonText="Download artifacts" />)
    await user.click(screen.getByRole('button', { name: 'Download the whole run' }))
    expect(screen.getByRole('link', { name: 'Download zip' })).toHaveAttribute('href', '/api/review-runs/r/artifacts.zip?include=decisions')
  })

  test('a click on the control or inside the picker never reaches the node or row it sits on', async () => {
    const user = userEvent.setup()
    const parent = vi.fn()
    renderWithProviders(
      <div onClick={parent}>
        <ReviewDownloadMenu runId="r" target={{ nodes: ['intake'] }} label="section Intake" />
      </div>,
    )

    await user.click(screen.getByRole('button', { name: 'Download section Intake' }))
    await user.click(screen.getByRole('checkbox', { name: /^Inputs/ }))
    expect(parent).not.toHaveBeenCalled()
  })
})

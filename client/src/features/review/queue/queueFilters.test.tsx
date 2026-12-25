import { beforeEach, describe, expect, it, vi } from 'vitest'
import { ApiError } from '../../../api/client'
import { renderWithProviders, screen, userEvent, waitFor } from '../../../test/utils'
import { QueueFilterBar } from './QueueFilterBar'
import { combineQueries, invalidQueryMessage, readChipsParam, useQueueChips, writeChipsParam, type QueueFiltersDto } from './queueFilters'

/** GitHub #280: named filter chips from configuration and the viewer's own, kept in the URL and remembered for the viewer. */

const api = vi.hoisted(() => ({
  get: vi.fn(),
  put: vi.fn(),
}))

vi.mock('../../../api/client', async (original) => ({
  ...(await original<typeof import('../../../api/client')>()),
  apiGet: api.get,
  apiPut: api.put,
}))
vi.mock('../reviewApi', async (original) => ({
  ...(await original<typeof import('../reviewApi')>()),
  currentReviewApiMode: () => 'http',
}))

const HIDE_BOTS = { name: 'Hide bots', query: '-author:*[bot]', defaultOn: true, icon: 'robot', source: 'instance' }

function filters(over: Partial<QueueFiltersDto> = {}): QueueFiltersDto {
  return {
    filters: [HIDE_BOTS, { name: 'Blockers', query: 'blocker:>0', defaultOn: false, icon: null, source: 'team:acme/payments' }],
    saved: [],
    on: {},
    qualifiers: [{ qualifier: 'author', values: 'a login', example: '-author:*[bot]', meaning: "The pull request's author." }],
    ...over,
  }
}

function Harness({ search = '' }: { search?: string }) {
  const chips = useQueueChips()
  return (
    <>
      <QueueFilterBar
        chips={chips.chips}
        onToggle={chips.toggle}
        onRemove={chips.removeFilter}
        search={search}
        onSave={chips.saveFilter}
        saving={chips.saving}
        saveError={chips.saveError}
        qualifiers={chips.qualifiers}
        invalid={null}
      />
      <output data-testid="query">{chips.query}</output>
    </>
  )
}

describe('queue filter helpers', () => {
  it('ANDs the parts, each in parentheses, and sends a single part as it is', () => {
    expect(combineQueries(['-author:*[bot]', ' ', null, 'fix OR bug'])).toBe('(-author:*[bot]) (fix OR bug)')
    expect(combineQueries(['', 'waiting:me'])).toBe('waiting:me')
    expect(combineQueries([])).toBe('')
  })

  it('keeps the chips in the URL only while they differ from the configured defaults', () => {
    expect(writeChipsParam(['Hide bots'], ['Hide bots'])).toBeNull()
    expect(writeChipsParam([], ['Hide bots'])).toBe('none')
    expect(writeChipsParam(['Hide bots', 'Blockers'], ['Hide bots'])).toBe('Hide bots,Blockers')
    expect(readChipsParam(null)).toBeNull()
    expect(readChipsParam('none')).toEqual([])
    expect(readChipsParam('Hide bots, Blockers')).toEqual(['Hide bots', 'Blockers'])
  })

  it('reads the server message of a refused query and nothing else', () => {
    const refused = new ApiError(400, 'Bad Request', { code: 'invalid_query', detail: "Unknown qualifier 'nope:'. (at character 1)" })
    expect(invalidQueryMessage(refused)).toBe("Unknown qualifier 'nope:'. (at character 1)")
    expect(invalidQueryMessage(new ApiError(400, 'Bad Request', { code: 'other', detail: 'x' }))).toBeNull()
    expect(invalidQueryMessage(new Error('boom'))).toBeNull()
  })
})

describe('useQueueChips', () => {
  beforeEach(() => {
    api.get.mockReset()
    api.put.mockReset()
    window.history.replaceState(null, '', '/reviews')
  })

  it('starts a default-on chip on, and a toggle off writes the URL and remembers it for the viewer', async () => {
    const user = userEvent.setup()
    api.get.mockResolvedValue(filters())
    api.put.mockResolvedValue(filters({ on: { 'Hide bots': false } }))
    renderWithProviders(<Harness />)

    await waitFor(() => expect(screen.getByTestId('query')).toHaveTextContent('-author:*[bot]'))
    expect(api.get).toHaveBeenCalledWith('/review-queue-filters')

    await user.click(screen.getByText('Hide bots'))
    await waitFor(() => expect(api.put).toHaveBeenCalledWith('/review-queue-filters', { on: { 'Hide bots': false } }))
    await waitFor(() => expect(new URLSearchParams(window.location.search).get('chips')).toBe('none'))
    expect(screen.getByTestId('query')).toHaveTextContent(/^$/)
  })

  it("takes the URL's chips over the remembered toggles, and the remembered ones on a bare URL", async () => {
    api.get.mockResolvedValue(filters({ on: { 'Hide bots': false, Blockers: true } }))
    window.history.replaceState(null, '', '/reviews?chips=Hide%20bots')
    const first = renderWithProviders(<Harness />)
    await waitFor(() => expect(screen.getByTestId('query')).toHaveTextContent('-author:*[bot]'))
    first.unmount()

    window.history.replaceState(null, '', '/reviews')
    renderWithProviders(<Harness />)
    await waitFor(() => expect(screen.getByTestId('query')).toHaveTextContent('blocker:>0'))
  })

  it("saves the search as the viewer's own chip and deletes it again", async () => {
    const user = userEvent.setup()
    const mine = { name: 'Mine to review', query: 'waiting:me', defaultOn: false, icon: null, source: 'mine' }
    api.get.mockResolvedValue(filters())
    api.put.mockResolvedValueOnce(filters({ saved: [mine] })).mockResolvedValueOnce(filters())
    renderWithProviders(<Harness search="waiting:me" />)

    await screen.findByText('Hide bots')
    await user.click(screen.getByTestId('review-query-save'))
    await user.type(screen.getByTestId('review-query-save-name'), 'Mine to review')
    await user.click(screen.getByTestId('review-query-save-submit'))
    await waitFor(() =>
      expect(api.put).toHaveBeenCalledWith('/review-queue-filters', { saved: [{ name: 'Mine to review', query: 'waiting:me', default: 'off' }] }),
    )
    await user.click(await screen.findByLabelText('Delete the Mine to review filter'))
    await waitFor(() => expect(api.put).toHaveBeenLastCalledWith('/review-queue-filters', { saved: [] }))
  })
})

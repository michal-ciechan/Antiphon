import { notifications } from '@mantine/notifications'
import { HttpResponse, http } from 'msw'
import { beforeEach, describe, expect, it, vi } from 'vitest'
import { attentionKeys } from '../../api/attention'
import { server } from '../../test/mocks/server'
import { renderWithProviders, screen, userEvent, waitFor, within } from '../../test/utils'
import { BOARD_ID } from '../agents/agentsSeed'
import { AttentionPanel } from './AttentionPanel'
import { LEAKED_ROW, REFUSED_CLOSE_ROW, REFUSED_REOPEN_ROW, attentionOf } from './attentionSeed'

vi.mock('@mantine/notifications', () => ({ notifications: { show: vi.fn() } }))

const board = { boardId: BOARD_ID, boardName: 'payments-api', skips: [] as string[], refused: [] as { cardId: string; reason: string }[] }
let attentionReads = 0

async function rows() {
  attentionReads = 0
  server.use(http.get('/api/attention', () => {
    attentionReads++
    return HttpResponse.json(attentionOf([REFUSED_CLOSE_ROW, REFUSED_REOPEN_ROW, LEAKED_ROW]))
  }))
  renderWithProviders(<AttentionPanel />)
  return screen.findAllByTestId('attention-row-TrackerPushRefused')
}

/** Presses "Try again" on the finished card's line, whose issue is #142, and gives what the app then says. */
async function tryAgain(answer: () => Response) {
  const asked: string[] = []
  server.use(http.post('/api/boards/:id/tracker/sync', ({ params }) => { asked.push(String(params.id)); return answer() }))
  const [close] = await rows()
  const before = attentionReads
  await userEvent.click(within(close).getByRole('button', { name: 'Try again' }))
  await waitFor(() => expect(notifications.show).toHaveBeenCalledTimes(1))
  expect(asked).toEqual([BOARD_ID])
  await waitFor(() => expect(attentionReads).toBeGreaterThan(before))
  return vi.mocked(notifications.show).mock.calls[0][0]
}

describe('CARD-2879 refused push', () => {
  beforeEach(() => vi.mocked(notifications.show).mockClear())

  it('names both lines and offers both buttons', async () => {
    const [close, reopen] = await rows()
    for (const line of [close, reopen]) {
      expect(within(line).getByText('Not on GitHub')).toBeInTheDocument()
      expect(line).toHaveTextContent('GitHub refused the change (no permission). Every sync tries again.')
      expect(within(line).getAllByRole('button').map((b) => b.textContent)).toEqual(expect.arrayContaining(['Try again', 'Open card']))
    }
    expect(close).toHaveTextContent('Done here, but issue #142 is still open on GitHub.')
    expect(reopen).toHaveTextContent('Open here, but issue #157 is still closed on GitHub.')
  })

  it.each([
    ['worked', { ...board, skips: ['#157 not opened: 403'], refused: [{ cardId: 'card-440', reason: 'no permission' }] },
      'green', 'Issue #142 is up to date on GitHub.'],
    ['was refused again', { ...board, skips: ['#142 not closed: 404'], refused: [{ cardId: 'card-431', reason: 'not found' }] },
      'red', 'GitHub refused again (not found).'],
    ['met an outage', { ...board, skips: ['#142 not closed: 502'] }, 'red', 'The sync could not update issue #142. Every sync tries again.'],
    ['failed', { ...board, error: 'no answer' }, 'red', 'The sync could not update issue #142. Every sync tries again.'],
    ['had no token', { ...board, skips: ["token_key 'gh' unresolved"] }, 'red', 'The sync could not update issue #142. Every sync tries again.'],
    ['found the issue gone', { ...board, skips: ['#142 skipped: GitHub answers 410 for this issue (deleted, moved or not visible)'] },
      'yellow', 'Issue #142 is no longer in this repository.'],
    ['is another issue’s matter', { ...board, skips: ['#1420 not closed: 502'] }, 'green', 'Issue #142 is up to date on GitHub.'],
  ])('says so when the try %s', async (_, result, color, message) => {
    expect(await tryAgain(() => HttpResponse.json({ boards: [result] }))).toMatchObject({ color, message })
  })

  it('says that it worked also when the line went before the sync ended', async () => {
    let end = () => {}
    let gone = false
    server.use(
      http.get('/api/attention', () => HttpResponse.json(attentionOf(gone ? [LEAKED_ROW] : [REFUSED_CLOSE_ROW, LEAKED_ROW]))),
      http.post('/api/boards/:id/tracker/sync', async () => {
        await new Promise<void>((resolve) => { end = resolve })
        return HttpResponse.json({ boards: [board] })
      }),
    )
    const { queryClient } = renderWithProviders(<AttentionPanel />)
    await userEvent.click(within(await screen.findByTestId('attention-row-TrackerPushRefused')).getByRole('button', { name: 'Try again' }))
    gone = true
    await queryClient.invalidateQueries({ queryKey: attentionKeys.all })
    await waitFor(() => expect(screen.queryByTestId('attention-row-TrackerPushRefused')).not.toBeInTheDocument())
    expect(notifications.show).not.toHaveBeenCalled()
    end()
    await waitFor(() => expect(notifications.show).toHaveBeenCalledWith({ color: 'green', message: 'Issue #142 is up to date on GitHub.' }))
  })

  it('does not call a running sync a failure', async () => {
    const said = await tryAgain(() => HttpResponse.json(
      { title: 'Conflict', detail: 'Sync already running for this board.', code: 'tracker_sync_running' }, { status: 409 }))
    expect(said).toMatchObject({ message: 'A sync is already running. Look again in a moment.' })
    expect(said.color).not.toBe('red')
  })

  it('says why when the tracker is off', async () => {
    const said = await tryAgain(() => HttpResponse.json(
      { title: 'Conflict', detail: 'tracker block missing or inactive', code: 'tracker_inactive' }, { status: 409 }))
    expect(said).toMatchObject({ color: 'red', message: 'tracker block missing or inactive' })
  })
})

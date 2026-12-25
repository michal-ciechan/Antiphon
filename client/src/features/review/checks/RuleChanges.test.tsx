import { notifications } from '@mantine/notifications'
import { http, HttpResponse } from 'msw'
import { expect, test, vi } from 'vitest'
import { server } from '../../../test/mocks/server'
import { renderWithProviders, screen, userEvent, waitFor, within } from '../../../test/utils'
import { NOW } from '../run/runStorySeed'
import { RuleChanges } from './RuleChanges'
import { RuleChangesPage } from './RuleChangesPage'
import { patchHunk, splitPatch, stageOf } from './ruleChange'
import { DISMISSED_WEEKS, RULE_CHANGES } from './ruleChangeSeed'

const [ready, unsure] = RULE_CHANGES

test('the most dismissed check comes first, and only the buttons the server allows are there', async () => {
  const user = userEvent.setup()
  const act = vi.fn()
  renderWithProviders(<RuleChanges items={RULE_CHANGES} weeks={DISMISSED_WEEKS} now={NOW} onAct={act} />)
  const detail = screen.getByTestId('rule-change-detail')
  expect(detail).toHaveTextContent('9 of 14 dismissed')
  expect(detail).toHaveTextContent('payments-api#588')
  expect(detail).toHaveTextContent('all 5 real problems still found')
  expect(within(detail).queryByRole('button', { name: 'Edit' })).not.toBeInTheDocument()
  await user.click(within(detail).getByRole('button', { name: 'Approve and merge' }))
  await user.click(within(detail).getByRole('button', { name: 'Dismiss' }))
  expect(act.mock.calls.map((c) => [c[0].id, c[1]])).toEqual([['rc-1', 'approve'], ['rc-1', 'dismiss']])
})

test('an edit shows only the text a person wrote about, and keeps the header of the file', async () => {
  const user = userEvent.setup()
  const act = vi.fn()
  renderWithProviders(<RuleChanges items={[unsure]} weeks={[]} now={NOW} onAct={act} />)
  await user.click(screen.getByRole('button', { name: 'Edit' }))
  const box = screen.getByLabelText('The change')
  expect(box).not.toHaveValue(expect.stringContaining('provenance'))
  expect(screen.getByRole('button', { name: 'Approve and merge' })).toBeDisabled()
  await user.type(box, 'And its owner.')
  await user.click(screen.getByRole('button', { name: 'Save the change' }))
  expect(act).toHaveBeenCalledWith(unsure, 'edit', `${unsure.patchText}And its owner.`)
})

test('one that Antiphon is testing links to its pull request and needs no approval', async () => {
  renderWithProviders(<RuleChanges items={RULE_CHANGES} weeks={DISMISSED_WEEKS} now={NOW} onAct={vi.fn()} />)
  await userEvent.click(screen.getByTestId('rule-change-rc-4'))
  const detail = screen.getByTestId('rule-change-detail')
  expect(within(detail).getByRole('link', { name: /review-layers#47/ })).toBeInTheDocument()
  expect(within(detail).queryByRole('button', { name: 'Approve and merge' })).not.toBeInTheDocument()
  expect(within(detail).queryByRole('button', { name: 'Open a pull request now' })).not.toBeInTheDocument()
})

test('merged changes are apart, newest first, and say what happened to the check since', async () => {
  renderWithProviders(<RuleChanges items={RULE_CHANGES} weeks={DISMISSED_WEEKS} now={NOW} onAct={vi.fn()} />)
  expect(screen.queryByTestId('merged-rc-m1')).not.toBeInTheDocument()
  await userEvent.click(screen.getByText('Merged 7'))
  const rows = screen.getAllByTestId(/^merged-/)
  expect(rows.map((r) => r.dataset.testid)[0]).toBe('merged-rc-m1')
  expect(rows[0]).toHaveTextContent('too early')
  expect(screen.getByTestId('merged-rc-m2')).toHaveTextContent('47% → 11%')
  expect(screen.getByText(/4 dismissed less often, 1 about the same, 1 more often, 1 too early/)).toBeInTheDocument()
  expect(screen.queryByRole('button', { name: 'Dismiss' })).not.toBeInTheDocument()
})

test('a change the server says nobody else moves on needs you, whatever its state', () => {
  expect(stageOf({ ...ready, status: 'approved', needsPerson: true })).toBe('needs-you')
  expect(stageOf({ ...ready, status: 'passed', needsPerson: false })).toBe('antiphon')
  expect(stageOf({ ...ready, status: 'merged', needsPerson: true })).toBe('merged')
})

test('an added text reads as added lines without its header, a settings file as it will be', () => {
  expect(patchHunk(RULE_CHANGES[3])).toBe('@@ -0,0 +1,1 @@ added to “do-not-flag”\n+- One-off scripts under `tools/`: they run by hand and no test fakes their clock.')
  expect(patchHunk(RULE_CHANGES[2])).toBe('@@ -1,3 +1,3 @@\n checks:\n   CHK-0510:\n     severity: minor')
  expect(splitPatch({ ...ready, kind: 'new-check' }).head).toBe('')
})

const told = () => vi.spyOn(notifications, 'show').mockReturnValue('id')
const serve = () => server.use(http.get('/api/review-learn/changes', () =>
  HttpResponse.json({ changes: [ready], total: 600, weeks: DISMISSED_WEEKS, mayDecide: true })))

test('the page approves through the server and says when an approved change is not merged yet', async () => {
  serve()
  const [says, sent] = [told(), vi.fn()]
  server.use(http.post('/api/review-learn/proposals/:id/decision', async ({ params, request }) => {
    sent(params.id, await request.json())
    return HttpResponse.json({ change: { ...ready, status: 'approved' }, note: 'The pull request waits for its other proposals.' })
  }))
  renderWithProviders(<RuleChangesPage />)
  expect(await screen.findByText('Only the newest 1 of 600 are here.')).toBeInTheDocument()
  await userEvent.click(screen.getByRole('button', { name: 'Approve and merge' }))
  await waitFor(() => expect(says).toHaveBeenCalledWith(expect.objectContaining({ title: 'Not merged yet',
    message: 'The pull request waits for its other proposals.' })))
  expect(sent).toHaveBeenCalledWith('rc-1', { decision: 'approve' })
})

test('a refused action says why, and a page without access says so', async () => {
  serve()
  const says = told()
  server.use(http.post('/api/review-learn/proposals/:id/decision', () => HttpResponse.json({ detail: 'It is merged already.' }, { status: 409 })))
  const { unmount } = renderWithProviders(<RuleChangesPage />)
  await userEvent.click(await screen.findByRole('button', { name: 'Dismiss' }))
  await waitFor(() => expect(says).toHaveBeenCalledWith(expect.objectContaining({ color: 'danger', title: 'The change was not made' })))
  unmount()
  server.use(http.get('/api/review-learn/changes', () => HttpResponse.json({ detail: 'You need access.' }, { status: 403 })))
  renderWithProviders(<RuleChangesPage />)
  await waitFor(() => expect(screen.getByText('You need access.')).toBeInTheDocument(), { timeout: 5000 })
})

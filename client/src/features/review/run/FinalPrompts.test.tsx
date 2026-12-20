import { HttpResponse, http } from 'msw'
import { describe, expect, it } from 'vitest'
import type { FinalPrompts, PromptChange } from '../../../api/reviewConfig'
import { server } from '../../../test/mocks/server'
import { renderWithProviders, screen, userEvent, within } from '../../../test/utils'
import { createSeed, runIdFor } from '../fake/seed'
import { FinalPromptsPanel } from './FinalPrompts'

/**
 * GitHub #181: the final prompts of a run (every section coloured by its source, with token counts, cache breakpoints and whether it
 * matches the stored request), and change by prompt: a section picked, the change in words, the agent's proposal with its final-prompt
 * diff, then the pull request; a change on a locked section is shown refused with the guard that blocks it.
 */

const now = Date.parse('2026-12-07T12:00:00Z')
const run = createSeed(now).runs.find((r) => r.id === runIdFor(612)) ?? createSeed(now).runs[0]
const TEAM = 'team acme/payments@0123456789ab'

function prompts(): FinalPrompts {
  return {
    mode: 'run',
    runId: run.id,
    host: 'GitHub',
    repo: 'acme/widgets',
    layers: [],
    problems: [],
    changeRequests: [],
    prompts: [
      {
        key: 'reviewer/correctness',
        nodeId: 'reviewer',
        source: 'call-request',
        group: 'correctness',
        checkIds: ['SEED-0001'],
        dialect: 'anthropic-messages',
        tokens: 30,
        hash: 'a'.repeat(64),
        matchesRequest: true,
        requestUrl: `/api/review-runs/${run.id}/executions/e1/artifacts/call-1-request?attempt=1`,
        otherCalls: [],
        problems: [],
        parts: [
          {
            part: 'shared-prefix',
            text: 'Review acme/widgets.\n- Team rule.\n[diff]\n',
            cacheBreakpoint: true,
            tokens: 10,
            sections: [
              { text: 'Review acme/widgets.\n', kind: 'template-variable', source: 'reviewer brief#task', anchor: 'task', target: 'reviewer-brief', patchedBy: [], tokens: 5, guard: 'built-in lock reviewer-brief#task' },
              { text: '- Team rule.\n', kind: 'patch', source: 'reviewer brief#do-not-flag', anchor: 'do-not-flag', target: 'reviewer-brief', setBy: TEAM, layer: 'built-in', patchedBy: [`append by ${TEAM}`], tokens: 3, file: 'acme/payments-review:prompts/brief.patch.md', link: 'https://github.com/acme/payments-review/blob/0123/prompts/brief.patch.md', commitLink: 'https://github.com/acme/payments-review/commit/0123' },
              { text: '[diff]\n', kind: 'generated', source: 'diff', patchedBy: [], tokens: 2 },
            ],
          },
          {
            part: 'user-message',
            text: 'Answer format.\n',
            cacheBreakpoint: false,
            tokens: 4,
            sections: [{ text: 'Answer format.\n', kind: 'built-in', source: 'reviewer brief#answer-format', anchor: 'answer-format', target: 'reviewer-brief', patchedBy: [], tokens: 4, guard: 'built-in lock reviewer-brief#answer-format' }],
          },
        ],
      },
    ],
  }
}

function change(overrides: Partial<PromptChange>): PromptChange {
  return {
    id: 'c1', repo: 'acme/widgets', target: 'reviewer-brief', anchor: 'do-not-flag', request: 'ignore test-only secrets in fixtures',
    requestedBy: 'ops', status: 'proposed', costUsd: 0, createdAt: '2026-12-07T12:00:00Z', layerKind: 'repo', layer: 'repo@eeeeeeeeeeee',
    layerRepo: 'acme/widgets', filePath: '.antiphon/review/prompts/request-c1.patch.md', why: 'a rule about this repo',
    patchText: '---\npatches: reviewer-brief\n---\n@append do-not-flag\n- Test-only secrets in fixtures are not flagged.\n',
    promptDiff: '@@ line 2 @@\n+- Test-only secrets in fixtures are not flagged.\n', promptKey: 'reviewer/correctness', ...overrides,
  }
}

describe('FinalPromptsPanel', () => {
  it('shows each section by source with tokens and breakpoints, proposes a change on a picked section and opens its pull request', async () => {
    let asked: unknown = null
    let confirmed: unknown = null
    server.use(
      http.get(`/api/review-runs/${run.id}/prompts`, () => HttpResponse.json(prompts())),
      http.post('/api/review-prompt-changes', async ({ request }) => {
        asked = await request.json()
        return HttpResponse.json(change({}))
      }),
      http.post('/api/review-prompt-changes/c1/confirm', async ({ request }) => {
        confirmed = await request.json()
        return HttpResponse.json(change({ status: 'opened', pullRequestNumber: 7, pullRequestUrl: 'https://github.com/acme/widgets/pull/7' }))
      }),
    )
    renderWithProviders(<FinalPromptsPanel run={run} />)

    const prompt = await screen.findByTestId('final-prompt-reviewer/correctness')
    expect(within(prompt).getByTestId('matches-request')).toHaveTextContent('matches the stored request byte for byte')
    const prefix = within(prompt).getByTestId('final-part-shared-prefix')
    expect(within(prefix).getByText('cache breakpoint')).toBeInTheDocument()
    const patched = within(prefix).getByText('- Team rule.')
    expect(patched).toHaveAttribute('data-kind', 'patch')
    expect(within(prefix).getByText('[diff]')).toHaveAttribute('data-kind', 'generated')
    expect(within(prompt).getByText('acme/payments-review:prompts/brief.patch.md')).toHaveAttribute('href', expect.stringContaining('/blob/'))

    await userEvent.click(patched)
    const box = await screen.findByTestId('request-change')
    await userEvent.type(within(box).getByLabelText('The change, in words'), 'ignore test-only secrets in fixtures')
    await userEvent.click(within(box).getByRole('button', { name: 'Propose the change' }))
    expect(await screen.findByTestId('prompt-change-diff')).toHaveTextContent('Test-only secrets in fixtures are not flagged.')
    expect(asked).toMatchObject({ runId: run.id, target: 'reviewer-brief', anchor: 'do-not-flag', promptKey: 'reviewer/correctness', request: 'ignore test-only secrets in fixtures' })

    await userEvent.click(screen.getByRole('button', { name: 'Open the pull request' }))
    expect(await screen.findByTestId('prompt-change-pr')).toHaveAttribute('href', 'https://github.com/acme/widgets/pull/7')
    expect(confirmed).toEqual({})
  })

  it('lists a model-cache hit with the run its prompt came from, and a System One decision as labelled readable fields', async () => {
    const origin = '11111111-2222-3333-4444-555555555555'
    const view = prompts()
    view.prompts = [
      {
        key: 'categorise',
        nodeId: 'categorise',
        source: 'cache-hit',
        dialect: 'system-one',
        checkIds: [],
        tokens: 12,
        hash: 'b'.repeat(64),
        matchesRequest: true,
        otherCalls: [],
        problems: [`Cache hit (#118, key abc): no call was made; this is the prompt of the call that first made the answer, in run ${origin}.`],
        cacheOrigin: { key: 'abc', promptFrom: 'origin-call', runId: origin, nodeId: 'categorise', callId: '99999999-0000-0000-0000-000000000000' },
        parts: [
          {
            part: 'state',
            text: "Title: Use `Math.Round` + don't round twice\n",
            cacheBreakpoint: false,
            tokens: 10,
            requestPath: '/state',
            sections: [{ text: "Title: Use `Math.Round` + don't round twice\n", kind: 'template-variable', source: 'categorise state template (repo)', patchedBy: [], tokens: 10 }],
          },
          {
            part: 'question',
            name: 'change_kind',
            text: 'What kind of change is this?',
            cacheBreakpoint: false,
            tokens: 7,
            requestPath: '/questions/change_kind/instructions',
            sections: [{ text: 'What kind of change is this?', kind: 'built-in', source: 'categorise question change_kind (choice)', patchedBy: [], tokens: 7 }],
          },
        ],
      },
      { key: 'verify', nodeId: 'verify', source: 'cache-hit', checkIds: [], tokens: 0, hash: '', otherCalls: [], problems: ['Cache hit: the entry is no longer stored.'], cacheOrigin: { key: 'def', promptFrom: 'none' }, parts: [] },
    ]
    server.use(http.get(`/api/review-runs/${run.id}/prompts`, () => HttpResponse.json(view)))
    renderWithProviders(<FinalPromptsPanel run={run} />)

    const prompt = await screen.findByTestId('final-prompt-categorise')
    expect(within(prompt).getByTestId('cache-origin')).toHaveTextContent('prompt from run 11111111')
    expect(within(prompt).getByRole('link', { name: '11111111' })).toHaveAttribute('href', `/reviews/${origin}`)
    expect(within(prompt).getByText("Title: Use `Math.Round` + don't round twice")).toHaveAttribute('data-kind', 'template-variable')
    expect(within(within(prompt).getByTestId('final-part-question-change_kind')).getByText('question: change_kind')).toBeInTheDocument()
    expect(within(prompt).getByText('/questions/change_kind/instructions')).toBeInTheDocument()

    await userEvent.click(screen.getByText('verify'))
    const gone = await screen.findByTestId('final-prompt-verify')
    expect(within(gone).getByTestId('cache-origin')).toHaveTextContent('prompt from an unknown or unreadable run')
    expect(within(gone).getByText('No prompt text could be read for this execution.')).toBeInTheDocument()
  })

  it('CARD-2537 D-6: the opened change links only its layer repo pull request', async () => {
    server.use(
      http.get(`/api/review-runs/${run.id}/prompts`, () => HttpResponse.json(prompts())),
      http.post('/api/review-prompt-changes', () => HttpResponse.json(change({}))),
      http.post('/api/review-prompt-changes/c1/confirm', () =>
        HttpResponse.json(change({ status: 'opened', pullRequestNumber: 7, pullRequestUrl: 'http://evil.example/acme/widgets/pull/7' }))),
    )
    renderWithProviders(<FinalPromptsPanel run={run} />)

    const prompt = await screen.findByTestId('final-prompt-reviewer/correctness')
    await userEvent.click(within(prompt).getByText('- Team rule.'))
    const box = await screen.findByTestId('request-change')
    await userEvent.type(within(box).getByLabelText('The change, in words'), 'ignore test-only secrets in fixtures')
    await userEvent.click(within(box).getByRole('button', { name: 'Propose the change' }))
    await userEvent.click(await screen.findByRole('button', { name: 'Open the pull request' }))
    expect(await screen.findByTestId('prompt-change-pr')).toHaveAttribute('href', 'https://github.com/acme/widgets/pull/7')
  })

  it('CARD-2537 D-6: the change table links only a pull request of the change layer repo', async () => {
    const listed: FinalPrompts = {
      ...prompts(),
      changeRequests: [
        change({ id: 'c7', status: 'opened', pullRequestNumber: 7, pullRequestUrl: 'http://evil.example/x' }),
        change({ id: 'c8', status: 'opened', pullRequestNumber: 8, pullRequestUrl: 'https://github.com/evil/widgets/pull/8' }),
        change({ id: 'c9', status: 'opened', layerRepo: null, pullRequestNumber: 9, pullRequestUrl: 'javascript:alert(1)' }),
      ],
    }
    server.use(http.get(`/api/review-runs/${run.id}/prompts`, () => HttpResponse.json(listed)))
    renderWithProviders(<FinalPromptsPanel run={run} />)

    const table = await screen.findByTestId('prompt-changes')
    expect(within(table).getByText('#7')).toHaveAttribute('href', 'https://github.com/acme/widgets/pull/7')
    expect(within(table).getByText('#8')).toHaveAttribute('href', 'https://github.com/acme/widgets/pull/8')
    expect(within(table).getByText('#9').closest('a')).toBeNull()
  })

  it('shows a change on a locked section as refused, naming the guard', async () => {
    server.use(
      http.get(`/api/review-runs/${run.id}/prompts`, () => HttpResponse.json(prompts())),
      http.post('/api/review-prompt-changes', () =>
        HttpResponse.json(change({ anchor: 'answer-format', status: 'refused', guard: 'built-in lock reviewer-brief#answer-format (set by built-in)', promptDiff: null, problem: 'A guard refuses this change.' })),
      ),
    )
    renderWithProviders(<FinalPromptsPanel run={run} />)

    const prompt = await screen.findByTestId('final-prompt-reviewer/correctness')
    await userEvent.click(within(prompt).getByText('Answer format.'))
    const box = await screen.findByTestId('request-change')
    await userEvent.type(within(box).getByLabelText('The change, in words'), 'answer in JSON')
    await userEvent.click(within(box).getByRole('button', { name: 'Propose the change' }))
    expect(await screen.findByTestId('prompt-change-guard')).toHaveTextContent('built-in lock reviewer-brief#answer-format')
    expect(screen.queryByRole('button', { name: 'Open the pull request' })).not.toBeInTheDocument()
  })
})

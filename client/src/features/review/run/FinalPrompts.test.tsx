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

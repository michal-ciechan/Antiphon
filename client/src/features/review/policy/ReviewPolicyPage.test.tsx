import { HttpResponse, http } from 'msw'
import { afterEach, beforeEach, describe, expect, test } from 'vitest'
import type { PolicyDiffEntry, PolicyLayer } from '../../../api/reviewPolicy'
import { server } from '../../../test/mocks/server'
import { renderWithProviders, screen, userEvent, within } from '../../../test/utils'
import { forceReviewApiMode } from '../reviewApi'
import { ReviewPolicyPage } from './ReviewPolicyPage'

// CARD-2450: the review policy authoring screen over the GitHub #160 layer routes: list, edit (PUT), delete, revisions with a
// diff, and a preview. The request bytes are the oracle, so the real reviewPolicyApi runs against msw handlers.

interface Captured {
  method: string
  pathname: string
  search: URLSearchParams
  body: unknown
}

function layer(overrides: Partial<PolicyLayer> = {}): PolicyLayer {
  return {
    scope: 'org',
    key: 'acme',
    revision: 1,
    policy: {},
    updatedBy: 'ops@acme.example',
    updatedAt: '2026-12-18T10:00:00Z',
    reason: 'baseline',
    deleted: false,
    bundle: null,
    ...overrides,
  }
}

const ORG = layer()
const TEAM = layer({
  scope: 'team',
  key: 'acme/pay',
  revision: 3,
  updatedBy: 'lead@acme.example',
  updatedAt: '2026-12-18T11:00:00Z',
  reason: 'pilot',
  policy: { approval: { blockAtLeast: 'blocker' } },
  bundle: {
    repo: 'acme/policy',
    path: 'teams/pay/policy.yaml',
    baseRef: null,
    pullRequestNumber: 12,
    pullRequestUrl: 'https://github.com/acme/policy/pull/12',
  },
})

const PROBLEM_403 = () =>
  HttpResponse.json(
    {
      type: 'about:blank',
      title: 'Forbidden',
      status: 403,
      code: 'review_policy_admin_required',
      detail: 'Writing the org layer needs a policy administrator.',
    },
    { status: 403, headers: { 'Content-Type': 'application/problem+json' } },
  )

const HOLD_202 = () =>
  HttpResponse.json(
    {
      id: '33333333-3333-3333-3333-333333333333',
      source: 'policy',
      suite: 'policy-activation',
      baselineEvalId: 'e-base',
      candidateEvalId: 'e-cand',
      state: 'Pending',
      reason: 'The activation comparison is queued.',
      liveHash: 'aaa',
      candidateHash: 'bbb',
      at: '2026-12-19T08:00:00Z',
    },
    { status: 202 },
  )

async function capture(request: Request): Promise<Captured> {
  const url = new URL(request.url)
  const text = request.method === 'GET' || request.method === 'DELETE' ? '' : await request.text()
  return { method: request.method, pathname: url.pathname, search: url.searchParams, body: text ? JSON.parse(text) : undefined }
}

/** The list, the revisions and the diff (empty by default); the write routes are added by the test. */
function seed(sent: Captured[], revisions: PolicyLayer[] = [], diff: PolicyDiffEntry[] = []) {
  server.use(
    http.get('/api/review-policy/layers', () => HttpResponse.json([ORG, TEAM])),
    http.get('/api/review-policy/layers/*', async ({ request }) => {
      const captured = await capture(request)
      sent.push(captured)
      if (captured.pathname.endsWith('/revisions')) return HttpResponse.json(revisions)
      if (captured.pathname.endsWith('/diff')) return HttpResponse.json(diff)
      return HttpResponse.json(null, { status: 404 })
    }),
  )
}

async function selectTeam(user: ReturnType<typeof userEvent.setup>) {
  await user.click(await screen.findByTestId('review-policy-layer-team-acme/pay'))
}

async function pasteInto(user: ReturnType<typeof userEvent.setup>, box: HTMLElement, text: string) {
  await user.clear(box)
  await user.click(box)
  await user.paste(text)
}

beforeEach(() => forceReviewApiMode('http'))
afterEach(() => forceReviewApiMode(null))

describe('CARD-2450 review policy authoring screen', () => {
  test('C2450_lists_stored_layers_with_revision_author_and_bundle_pr', async () => {
    const sent: Captured[] = []
    seed(sent)
    renderWithProviders(<ReviewPolicyPage />)

    const team = await screen.findByTestId('review-policy-layer-team-acme/pay')
    expect(screen.getByTestId('review-policy-layer-org-acme')).toHaveTextContent('ops@acme.example')
    expect(within(team).getByText('3')).toBeInTheDocument()
    expect(team).toHaveTextContent('lead@acme.example')
    expect(within(team).getByTestId('review-policy-bundle-pr')).toHaveAttribute('href', 'https://github.com/acme/policy/pull/12')
  })

  test('C2537_bundle_pr_links_only_a_pull_request_of_the_bundle_repo', async () => {
    const sent: Captured[] = []
    seed(sent)
    const bundle = (key: string, repo: string, pullRequestUrl: string) =>
      layer({ scope: 'team', key, bundle: { repo, path: 'p.yaml', baseRef: null, pullRequestNumber: 12, pullRequestUrl } })
    server.use(
      http.get('/api/review-policy/layers', () =>
        HttpResponse.json([
          bundle('acme/http', 'acme/policy', 'http://evil.example/x'),
          bundle('acme/other', 'acme/policy', 'https://github.com/evil/policy/pull/12'),
          bundle('acme/js', 'policy', 'javascript:alert(1)'),
        ]),
      ),
    )
    renderWithProviders(<ReviewPolicyPage />)

    const http1 = await screen.findByTestId('review-policy-layer-team-acme/http')
    expect(within(http1).getByText('acme/policy PR #12')).toHaveAttribute('href', 'https://github.com/acme/policy/pull/12')
    const other = screen.getByTestId('review-policy-layer-team-acme/other')
    expect(within(other).getByText('acme/policy PR #12')).toHaveAttribute('href', 'https://github.com/acme/policy/pull/12')
    const js = screen.getByTestId('review-policy-layer-team-acme/js')
    expect(within(js).getByText('policy PR #12').closest('a')).toBeNull()
  })

  test('C2450_save_puts_parsed_policy_and_reason_to_the_layer_route', async () => {
    const sent: Captured[] = []
    seed(sent)
    server.use(
      http.put('/api/review-policy/layers/*', async ({ request }) => {
        sent.push(await capture(request))
        return HttpResponse.json(layer({ ...TEAM, revision: 4, policy: { approval: { blockAtLeast: 'major' } }, reason: 'relax pay', bundle: null }))
      }),
    )
    renderWithProviders(<ReviewPolicyPage />)
    const user = userEvent.setup()

    await selectTeam(user)
    await pasteInto(user, screen.getByTestId('review-policy-json'), '{"approval":{"blockAtLeast":"major"}}')
    await user.type(screen.getByTestId('review-policy-reason'), 'relax pay')
    await user.click(screen.getByTestId('review-policy-save'))

    expect(await screen.findByTestId('review-policy-result')).toHaveTextContent('Saved revision 4')
    const puts = sent.filter((c) => c.method === 'PUT')
    expect(puts).toHaveLength(1)
    expect(puts[0].pathname).toBe('/api/review-policy/layers/team/acme%2Fpay')
    expect(puts[0].body).toEqual({ policy: { approval: { blockAtLeast: 'major' } }, reason: 'relax pay' })
  })

  test('C2450_invalid_json_blocks_save_and_sends_nothing', async () => {
    const sent: Captured[] = []
    seed(sent)
    server.use(
      http.put('/api/review-policy/layers/*', async ({ request }) => {
        sent.push(await capture(request))
        return HttpResponse.json(TEAM)
      }),
    )
    renderWithProviders(<ReviewPolicyPage />)
    const user = userEvent.setup()

    await selectTeam(user)
    await pasteInto(user, screen.getByTestId('review-policy-json'), '{"approval":')
    await user.click(screen.getByTestId('review-policy-save'))

    expect(await screen.findByText(/not valid JSON/)).toBeInTheDocument()
    expect(sent.filter((c) => c.method === 'PUT')).toHaveLength(0)
    expect(screen.queryByTestId('review-policy-result')).not.toBeInTheDocument()
  })

  test('C2450_server_refusal_shows_the_problem_text', async () => {
    const sent: Captured[] = []
    seed(sent)
    server.use(
      http.put('/api/review-policy/layers/*', async ({ request }) => {
        sent.push(await capture(request))
        return PROBLEM_403()
      }),
    )
    renderWithProviders(<ReviewPolicyPage />)
    const user = userEvent.setup()

    await screen.findByTestId('review-policy-layer-org-acme')
    await user.click(screen.getByTestId('review-policy-new'))
    await user.selectOptions(screen.getByTestId('review-policy-scope'), 'org')
    await user.type(screen.getByTestId('review-policy-key'), 'acme')
    await pasteInto(user, screen.getByTestId('review-policy-json'), '{}')
    await user.click(screen.getByTestId('review-policy-save'))

    const error = await screen.findByTestId('review-policy-error')
    expect(error).toHaveTextContent('Writing the org layer needs a policy administrator.')
    expect(error).toHaveTextContent('review_policy_admin_required')
    expect(screen.queryByTestId('review-policy-result')).not.toBeInTheDocument()
    expect(sent.filter((c) => c.method === 'PUT').map((c) => c.pathname)).toEqual(['/api/review-policy/layers/org/acme'])
  })

  test('C2450_held_write_shows_the_activation_hold_not_a_revision', async () => {
    const sent: Captured[] = []
    seed(sent)
    server.use(
      http.put('/api/review-policy/layers/*', async ({ request }) => {
        sent.push(await capture(request))
        return HOLD_202()
      }),
    )
    renderWithProviders(<ReviewPolicyPage />)
    const user = userEvent.setup()

    await selectTeam(user)
    await pasteInto(user, screen.getByTestId('review-policy-json'), '{"approval":{"blockAtLeast":"major"}}')
    await user.type(screen.getByTestId('review-policy-reason'), 'relax pay')
    await user.click(screen.getByTestId('review-policy-save'))

    const hold = await screen.findByTestId('review-policy-hold')
    expect(hold).toHaveTextContent('Pending')
    expect(hold).toHaveTextContent('The activation comparison is queued.')
    expect(screen.queryByText(/Saved revision/)).not.toBeInTheDocument()
    expect(screen.queryByTestId('review-policy-result')).not.toBeInTheDocument()
  })

  test('C2450_selecting_a_revision_shows_its_diff', async () => {
    const sent: Captured[] = []
    const diff: PolicyDiffEntry[] = [{ path: 'approval.blockAtLeast', before: 'major', after: 'blocker' }]
    seed(sent, [TEAM, layer({ ...TEAM, revision: 2, reason: 'tighten' }), layer({ ...TEAM, revision: 1, reason: 'first' })], diff)
    renderWithProviders(<ReviewPolicyPage />)
    const user = userEvent.setup()

    await selectTeam(user)
    await user.click(await screen.findByTestId('review-policy-revision-2'))

    const row = await screen.findByTestId('review-policy-diff-approval.blockAtLeast')
    expect(row).toHaveTextContent('major')
    expect(row).toHaveTextContent('blocker')
    const diffs = sent.filter((c) => c.pathname.endsWith('/diff'))
    expect(diffs).toHaveLength(1)
    expect(diffs[0].pathname).toBe('/api/review-policy/layers/team/acme%2Fpay/diff')
    expect(diffs[0].search.get('to')).toBe('2')
  })

  test('C2450_delete_sends_the_reason', async () => {
    const sent: Captured[] = []
    seed(sent)
    server.use(
      http.delete('/api/review-policy/layers/*', async ({ request }) => {
        sent.push(await capture(request))
        return new HttpResponse(null, { status: 204 })
      }),
    )
    renderWithProviders(<ReviewPolicyPage />)
    const user = userEvent.setup()

    await selectTeam(user)
    await user.type(screen.getByTestId('review-policy-reason'), 'retire pilot')
    await user.click(screen.getByTestId('review-policy-delete'))

    expect(await screen.findByTestId('review-policy-result')).toHaveTextContent('Deleted')
    const deletes = sent.filter((c) => c.method === 'DELETE')
    expect(deletes).toHaveLength(1)
    expect(deletes[0].pathname).toBe('/api/review-policy/layers/team/acme%2Fpay')
    expect(deletes[0].search.get('reason')).toBe('retire pilot')
  })

  test('C2450_preview_posts_overrides_and_lists_values_with_sources', async () => {
    const sent: Captured[] = []
    seed(sent)
    server.use(
      http.post('/api/review-policy/preview', async ({ request }) => {
        sent.push(await capture(request))
        return HttpResponse.json({
          hash: 'feedface0123456789',
          source: 'instance + run',
          policy: {},
          values: [
            { path: 'humanRequiredCategories', value: ['auth'], source: 'run', detail: 'run overrides' },
            { path: 'post[round=1].minConfidence', value: 0.5, source: 'default' },
          ],
          layers: [],
          warnings: ['team acme/widgets has no stored layer'],
        })
      }),
    )
    renderWithProviders(<ReviewPolicyPage />)
    const user = userEvent.setup()

    await user.type(await screen.findByTestId('review-policy-preview-repo'), 'acme/widgets')
    await pasteInto(user, screen.getByTestId('review-policy-preview-overrides'), '{"humanRequiredCategories":["auth"]}')
    await user.click(screen.getByTestId('review-policy-preview-run'))

    const value = await screen.findByTestId('policy-value-humanRequiredCategories')
    expect(within(value).getByText('run')).toBeInTheDocument()
    expect(screen.getByText('team acme/widgets has no stored layer')).toBeInTheDocument()
    const posts = sent.filter((c) => c.method === 'POST')
    expect(posts).toHaveLength(1)
    expect(posts[0].body).toMatchObject({ repo: 'acme/widgets', policyOverrides: { humanRequiredCategories: ['auth'] } })
  })

  test('C2450_pull_request_mode_save_shows_the_bundle_pr', async () => {
    const sent: Captured[] = []
    seed(sent)
    server.use(
      http.put('/api/review-policy/layers/*', async ({ request }) => {
        sent.push(await capture(request))
        return HttpResponse.json(
          layer({
            ...TEAM,
            revision: 4,
            bundle: {
              repo: 'acme/policy',
              path: 'teams/pay/policy.yaml',
              baseRef: null,
              pullRequestNumber: 13,
              pullRequestUrl: 'https://github.com/acme/policy/pull/13',
            },
          }),
        )
      }),
    )
    renderWithProviders(<ReviewPolicyPage />)
    const user = userEvent.setup()

    await selectTeam(user)
    await pasteInto(user, screen.getByTestId('review-policy-json'), '{"approval":{"blockAtLeast":"major"}}')
    await user.type(screen.getByTestId('review-policy-reason'), 'relax pay')
    await user.click(screen.getByTestId('review-policy-save'))

    const result = await screen.findByTestId('review-policy-result')
    expect(within(result).getByTestId('review-policy-bundle-pr')).toHaveAttribute('href', 'https://github.com/acme/policy/pull/13')
  })
})

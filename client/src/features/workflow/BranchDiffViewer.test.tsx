import { HttpResponse, http } from 'msw'
import { describe, expect, test } from 'vitest'
import { server } from '../../test/mocks/server'
import { renderWithProviders, screen } from '../../test/utils'
import { BranchDiffViewer } from './BranchDiffViewer'

const workflowId = '33333333-3333-3333-3333-333333333333'

function serve(prUrl: string) {
  server.use(
    http.get('/api/workflows/:id/branch-diff', () =>
      HttpResponse.json({
        baseBranch: 'master', headBranch: 'feat/x', prNumber: 12, prUrl, prState: 'open',
        files: [{ filename: 'a.ts', additions: 1, deletions: 0, patch: '@@ -0,0 +1 @@\n+a' }],
      }),
    ),
  )
}

describe('the branch diff PR badge links only a checked PR URL (CARD-2537 D-3)', () => {
  test.each([
    ['an http: URL', 'http://evil.example/acme/api/pull/12'],
    ['another number', 'https://github.example/acme/api/pull/9'],
    ['a non-PR path', 'https://evil.example/x'],
    ['a javascript: URL', 'javascript:alert(1)//'],
  ])('%s gives no link', async (_name, url) => {
    serve(url)
    renderWithProviders(<BranchDiffViewer workflowId={workflowId} />)
    expect(await screen.findByText('PR #12')).toBeInTheDocument()
    expect(screen.queryByRole('link')).toBeNull()
  })

  test('an https pull request URL of that number links, without query', async () => {
    serve('https://ghe.example/acme/api/pull/12?x=1')
    renderWithProviders(<BranchDiffViewer workflowId={workflowId} />)
    expect(await screen.findByText('PR #12')).toBeInTheDocument()
    expect(screen.getByRole('link')).toHaveAttribute('href', 'https://ghe.example/acme/api/pull/12')
  })
})

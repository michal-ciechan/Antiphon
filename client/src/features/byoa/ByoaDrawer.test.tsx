import { HttpResponse, http } from 'msw'
import { act } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import type { ByoaAuthModeDto } from '../../api/byoa'
import { server } from '../../test/mocks/server'
import { renderWithProviders, screen, userEvent, waitFor } from '../../test/utils'
import { useByoaContextStore } from './byoaContext'
import { ByoaDrawer } from './ByoaDrawer'

/**
 * GitHub #113: the BYOA drawer previews exactly what it copies. Toggles change the preview and its size; Copy prompt
 * copies the preview without a key; Copy JSON uses application/json where the clipboard takes it.
 */

const KEY_SHAPE = /byoa_[A-Za-z0-9_-]{43}/

const AUTH: ByoaAuthModeDto = {
  mode: 'direct',
  keyHeader: 'X-Antiphon-Api-Key',
  keyEnvironmentVariable: 'ANTIPHON_API_KEY',
  keysReachApp: true,
  deviceFlowCommand: null,
  tokenHeader: 'Authorization',
  tokenEnvironmentVariable: 'ANTIPHON_TOKEN',
  baseUrl: null,
  viewerLogin: 'alice',
  keyAuthenticated: false,
}

let writeText: ReturnType<typeof vi.fn>
let write: ReturnType<typeof vi.fn>

beforeEach(() => {
  writeText = vi.fn().mockResolvedValue(undefined)
  write = vi.fn().mockResolvedValue(undefined)
  Object.defineProperty(navigator, 'clipboard', { value: { writeText, write }, configurable: true })
  server.use(http.get('/api/byoa/auth', () => HttpResponse.json(AUTH)))
  act(() => {
    useByoaContextStore.setState({ page: null, selections: {} })
    useByoaContextStore.getState().setPage('test', {
      area: 'reviews',
      title: 'Review run: octo/repo #42',
      route: '/reviews/:runId',
      guide: 'reviews',
      ids: { runId: 'run-1' },
      visible: { status: 'AtGate' },
      items: [{ kind: 'finding', id: 'f-2', label: 'F2 Minor: unused import', fields: { severity: 'Minor' }, body: 'VISIBLE-BODY' }],
    })
    useByoaContextStore.getState().setSelection('finding', {
      items: [{ kind: 'finding', id: 'f-1', label: 'F1 Blocker: SQL injection', fields: { severity: 'Blocker' }, body: 'SELECTED-BODY', diff: '@@ -1 +1 @@\n-a\n+b' }],
    })
  })
})

afterEach(() => {
  vi.unstubAllGlobals()
  act(() => useByoaContextStore.setState({ page: null, selections: {} }))
})

function readBlob(blob: Blob): Promise<string> {
  return new Promise((resolve, reject) => {
    const reader = new FileReader()
    reader.onload = () => resolve(String(reader.result))
    reader.onerror = () => reject(reader.error)
    reader.readAsText(blob)
  })
}

function preview(): string {
  return screen.getByTestId('byoa-preview').textContent ?? ''
}

describe('ByoaDrawer', () => {
  it('previews the page and selection, and the toggles change the preview and its size', async () => {
    renderWithProviders(<ByoaDrawer opened onClose={() => undefined} />)
    await waitFor(() => expect(preview()).toContain('You are helping for alice'))
    expect(preview()).toContain('# Antiphon: Review run: octo/repo #42')
    expect(preview()).toContain('finding: F1 Blocker: SQL injection (id f-1)')
    expect(preview()).toContain('SELECTED-BODY')
    expect(preview()).toContain('VISIBLE-BODY')
    expect(preview()).not.toContain('```diff')

    const user = userEvent.setup()
    const sizeBefore = screen.getByTestId('byoa-size').textContent

    await user.click(screen.getByLabelText('Diffs'))
    expect(preview()).toContain('```diff')

    await user.click(screen.getByLabelText('Selected items only'))
    expect(preview()).not.toContain('VISIBLE-BODY')
    expect(preview()).toContain('SELECTED-BODY')

    await user.click(screen.getByLabelText('Bodies'))
    expect(preview()).not.toContain('SELECTED-BODY')
    expect(screen.getByTestId('byoa-size').textContent).not.toBe(sizeBefore)
  })

  it('copies the previewed prompt with no key in it, naming ANTIPHON_API_KEY', async () => {
    renderWithProviders(<ByoaDrawer opened onClose={() => undefined} />)
    await waitFor(() => expect(screen.getByTestId('byoa-auth-key')).toBeTruthy())
    const user = userEvent.setup()
    // userEvent.setup() installs its own clipboard; put the spy back.
    Object.defineProperty(navigator, 'clipboard', { value: { writeText, write }, configurable: true })
    await user.click(screen.getByTestId('byoa-copy-prompt'))

    expect(writeText).toHaveBeenCalledTimes(1)
    const copied = writeText.mock.calls[0][0] as string
    expect(copied).toBe(preview())
    expect(copied).toContain('ANTIPHON_API_KEY')
    expect(copied).toContain('Do not approve, decide a gate')
    expect(copied).not.toMatch(KEY_SHAPE)
  })

  it('copies JSON as application/json when the clipboard supports it, else as text', async () => {
    class FakeClipboardItem {
      static supports = (type: string) => type === 'application/json' || type === 'text/plain'
      items: Record<string, Blob>
      constructor(items: Record<string, Blob>) {
        this.items = items
      }
    }
    vi.stubGlobal('ClipboardItem', FakeClipboardItem)
    renderWithProviders(<ByoaDrawer opened onClose={() => undefined} />)
    await waitFor(() => expect(screen.getByTestId('byoa-auth-key')).toBeTruthy())
    const user = userEvent.setup()
    Object.defineProperty(navigator, 'clipboard', { value: { writeText, write }, configurable: true })

    await user.click(screen.getByTestId('byoa-copy-json'))
    expect(write).toHaveBeenCalledTimes(1)
    const item = (write.mock.calls[0][0] as FakeClipboardItem[])[0]
    expect(Object.keys(item.items)).toEqual(['application/json', 'text/plain'])
    const json = JSON.parse(await readBlob(item.items['application/json']))
    expect(json.schema).toBe('antiphon.byoa.page-context/v1')
    expect(json.ids.runId).toBe('run-1')
    expect(JSON.stringify(json)).not.toMatch(KEY_SHAPE)

    vi.stubGlobal('ClipboardItem', undefined)
    await user.click(screen.getByTestId('byoa-copy-json'))
    expect(writeText).toHaveBeenCalledTimes(1)
    expect(JSON.parse(writeText.mock.calls[0][0] as string).page.title).toBe('Review run: octo/repo #42')
  })

  it('behind a gateway that does not pass keys, shows the device-flow command and offers no key', async () => {
    server.use(http.get('/api/byoa/auth', () => HttpResponse.json({ ...AUTH, mode: 'header-identity', keysReachApp: false, deviceFlowCommand: 'antiphon-token --device', gatewaySetup: 'B' })))
    renderWithProviders(<ByoaDrawer opened onClose={() => undefined} />)
    await waitFor(() => expect(screen.getByTestId('byoa-auth-device-flow').textContent).toContain('antiphon-token --device'))
    expect(screen.queryByTestId('byoa-one-off')).toBeNull()
    expect(preview()).toContain('Authorization: Bearer $ANTIPHON_TOKEN')
    // GitHub #208: no credential source is configured, so none is offered; the guide names set-up B and shows the Envoy route.
    expect(screen.queryByTestId('byoa-gateway-credential')).toBeNull()
    expect(screen.getByTestId('byoa-gateway-setup').textContent).toContain('Set-up B')
  })

  it('GitHub #208: behind set-up C, names the forwarded token, offers a credential only on request, and warns once it is in the copy', async () => {
    let asked: unknown = null
    server.use(
      http.get('/api/byoa/auth', () =>
        HttpResponse.json({
          ...AUTH,
          mode: 'header-identity',
          keysReachApp: false,
          deviceFlowCommand: 'antiphon-token --device',
          proxyAuthorizationScheme: 'Bearer',
          forwardedAccessToken: true,
          gatewaySetup: 'C',
          credentialSource: 'token-exchange',
          forwardedTokenExpiresAt: '2026-12-08T11:00:00Z',
          envoySnippet: 'kind: HTTPRoute\n# x-antiphon-api-key',
        } satisfies ByoaAuthModeDto),
      ),
      http.post('/api/byoa/gateway-token', async ({ request }) => {
        asked = await request.json()
        return HttpResponse.json({
          source: 'token-exchange',
          token: 'fake-exchanged-test-token',
          header: 'Authorization',
          scheme: 'Bearer',
          environmentVariable: 'ANTIPHON_TOKEN',
          expiresAt: '2026-12-08T10:15:00Z',
          scope: 'antiphon.read',
          access: 'read',
          issuedAt: '2026-12-08T10:00:00Z',
        })
      }),
    )
    renderWithProviders(<ByoaDrawer opened onClose={() => undefined} />)
    await waitFor(() => expect(screen.getByTestId('byoa-gateway-setup').textContent).toContain('Set-up C'))
    expect(screen.getByTestId('byoa-gateway-forwarded').textContent).toContain('forwards your access token')
    expect(screen.getByTestId('byoa-envoy-snippet').textContent).toContain('x-antiphon-api-key')
    // Off by default: nothing is in the copy until asked for.
    expect(preview()).not.toContain('fake-exchanged-test-token')
    expect(screen.queryByTestId('byoa-gateway-credential-warning')).toBeNull()

    const user = userEvent.setup()
    await user.click(screen.getByTestId('byoa-gateway-credential'))
    await waitFor(() => expect(preview()).toContain("export ANTIPHON_TOKEN='fake-exchanged-test-token'"))
    expect(asked).toEqual({ access: 'read' })
    expect(preview()).toContain('expires 2026-12-08T10:15:00Z')
    expect(preview()).toContain('antiphon-token --device')
    expect(screen.getByTestId('byoa-gateway-credential-warning').textContent).toContain('AI tools keep chat history')

    await user.click(screen.getByText('Remove'))
    expect(preview()).not.toContain('fake-exchanged-test-token')
  })
})

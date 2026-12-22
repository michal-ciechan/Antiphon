import type { Meta, StoryObj } from '@storybook/react'
import { QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter, Route, Routes } from 'react-router'
import { userEvent, within } from 'storybook/test'
import { byoaKeys, type ByoaKeyCreatedDto } from '../../api/byoa'
import { storyClient } from '../../shared/chromeSeed'
import { status, stubApi, type StubRoutes } from '../../stories/support/stubApi'
import { ByoaGuidePage } from './ByoaGuidePage'
import { ByoaKeysPage } from './ByoaKeysPage'
import { byoaContextReset, GUIDE_MARKDOWN, KEY_REQUESTS, KEYS, SCOPES } from './byoaSeed'

/** The real BYOA pages: your agent keys (user menu) and a guide an agent and a person both read. */
const meta: Meta = {
  title: 'BYOA/Pages',
  parameters: { layout: 'fullscreen' },
  render: (_args, { parameters }) => {
    const client = storyClient()
    client.setQueryData(byoaKeys.guide('reviews'), GUIDE_MARKDOWN)
    return (
      <QueryClientProvider client={client}>
        <MemoryRouter initialEntries={[(parameters.path as string | undefined) ?? '/byoa/keys']}>
          <Routes>
            <Route path="/byoa/keys" element={<ByoaKeysPage />} />
            <Route path="/byoa/:area" element={<ByoaGuidePage />} />
          </Routes>
        </MemoryRouter>
      </QueryClientProvider>
    )
  },
}
export default meta

type Story = StoryObj

function keys(answer: StubRoutes[string], more: StubRoutes = {}) {
  return () => {
    const restore = stubApi({
      'GET /api/byoa/keys': answer, 'GET /api/byoa/scopes': SCOPES, 'GET /api/byoa/keys/:id/requests': KEY_REQUESTS,
      'GET /api/byoa/guides/:area': status(404), ...more,
    })
    return () => {
      restore()
      byoaContextReset()
    }
  }
}

/** Four keys: in use, one that may approve, one that ran out, one revoked. */
export const Keys: Story = { beforeEach: keys(KEYS) }

/** The first visit. */
export const NoKeysYet: Story = { beforeEach: keys([]) }

export const KeysLoadFailed: Story = { beforeEach: keys(status(500, { title: 'Server error' })) }

const MADE: ByoaKeyCreatedDto = {
  key: { ...KEYS[0], id: 'desktop', name: 'desktop codex' }, secret: '<your new key shows here, once>',
  environmentVariable: 'ANTIPHON_API_KEY', header: 'X-Antiphon-Api-Key',
}

/** Just made: the only time the key is shown. */
export const KeyMade: Story = {
  beforeEach: keys(KEYS.slice(0, 2), { 'POST /api/byoa/keys': MADE }),
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement)
    await userEvent.type(await canvas.findByRole('textbox', { name: 'Name' }), 'desktop codex')
    await userEvent.click(await canvas.findByTestId('byoa-create-key'))
    await canvas.findByTestId('byoa-key-created')
  },
}

/** What one key did, newest first: a write its scopes do not allow was refused. */
export const KeyHistory: Story = {
  beforeEach: keys(KEYS),
  play: async ({ canvasElement }) => {
    const row = await within(canvasElement).findByTestId('byoa-key-helper')
    await userEvent.click(within(row).getByRole('button', { name: 'History' }))
    await within(document.body).findByText('scope_denied')
  },
}

export const KeysOnPhone: Story = { globals: { viewport: { value: 'iphone12' } }, beforeEach: keys(KEYS) }

/** A guide: the Markdown an agent reads, for a person. */
export const Guide: Story = { parameters: { path: '/byoa/reviews' }, beforeEach: keys([]) }

/** A link to a guide that is not there. */
export const NoSuchGuide: Story = { parameters: { path: '/byoa/pull-requests' }, beforeEach: keys([]) }

/** Revoke was pressed once on a key that is in use. */
export const RevokePressed: Story = {
  beforeEach: () => {
    let list = KEYS
    return keys(KEYS, {
      'GET /api/byoa/keys': () => list,
      'POST /api/byoa/keys/:id/revoke': ({ params }) => {
        list = list.map((k) => (k.id === params.id ? { ...k, status: 'revoked' } : k))
        return undefined
      },
    })()
  },
  play: async ({ canvasElement }) => {
    await userEvent.click(await within(canvasElement).findByTestId('byoa-revoke-laptop'))
  },
}

import { HttpResponse, http } from 'msw'
import { describe, expect, it, vi } from 'vitest'
import { renderWithProviders, screen, userEvent, waitFor } from '../../test/utils'
import { server } from '../../test/mocks/server'
import type { ModelAvailabilityDto } from '../../api/modelAvailability'
import { ModelAvailabilityPanel } from './ModelAvailabilityPanel'

vi.mock('@mantine/notifications', () => ({ notifications: { show: vi.fn() } }))

const empty: ModelAvailabilityDto = {
  holds: [],
  available: ['fable', 'opus', 'sonnet', 'haiku', 'grok-4.7', 'gpt-6-astra', 'gpt-6.2-sol', 'gpt-5.6-luna'],
}

describe('ModelAvailabilityPanel', () => {
  it('shows the empty line when nothing is held', async () => {
    server.use(http.get('/api/model-availability', () => HttpResponse.json(empty)))
    renderWithProviders(<ModelAvailabilityPanel />)
    expect(await screen.findByText('All models available.')).toBeInTheDocument()
    expect(await screen.findByText(/available: fable, opus/)).toBeInTheDocument()
    expect(screen.getByText(/gpt-6.2-sol/)).toBeInTheDocument()
    expect(screen.getByRole('link', { name: 'Manage routing settings' })).toHaveAttribute(
      'href',
      '/settings?tab=routing',
    )
  })

  it('shows the reset timestamp, or until cleared when a hold has none', async () => {
    server.use(
      http.get('/api/model-availability', () =>
        HttpResponse.json({
          available: ['opus'],
          holds: [
            {
              id: 'hold-dated',
              kind: 'ClaudeCode',
              modelAlias: 'fable',
              source: 'Manual',
              disabledUntil: '2026-09-04T00:00:00Z',
              hitAt: '2026-09-01T12:00:00Z',
              reason: 'weekly cap',
              rawText: null,
              sourceSessionId: null,
              sourceTaskId: null,
            },
            {
              id: 'hold-open',
              kind: 'Grok',
              modelAlias: 'grok-4.7',
              source: 'AutoDetected',
              disabledUntil: null,
              hitAt: '2026-09-02T08:00:00Z',
              reason: 'usage wall',
              rawText: null,
              sourceSessionId: null,
              sourceTaskId: null,
            },
          ],
        } satisfies ModelAvailabilityDto),
      ),
    )
    renderWithProviders(<ModelAvailabilityPanel />)
    expect(await screen.findByText('2026-09-04T00:00:00Z')).toBeInTheDocument()
    expect(screen.getByText('until cleared')).toBeInTheDocument()
    expect(screen.getByText('usage wall')).toBeInTheDocument()
  })

  it('Hold PUTs kind, alias and until; Clear DELETEs that row', async () => {
    let snapshot: ModelAvailabilityDto = {
      holds: [
        {
          id: 'hold-1',
          kind: 'ClaudeCode',
          modelAlias: 'fable',
          source: 'Manual',
          disabledUntil: '2026-09-04T00:00:00Z',
          hitAt: '2026-09-01T12:00:00Z',
          reason: 'weekly cap',
          rawText: null,
          sourceSessionId: null,
          sourceTaskId: null,
        },
      ],
      available: ['opus', 'sonnet', 'haiku', 'grok-4.7'],
    }
    const puts: Array<{ url: string; body: unknown }> = []
    const deletes: string[] = []

    server.use(
      http.get('/api/model-availability', () => HttpResponse.json(snapshot)),
      http.put('/api/model-availability/:kind/:alias', async ({ request, params }) => {
        const body = await request.json()
        puts.push({ url: request.url, body })
        const hold = {
          id: 'hold-2',
          kind: String(params.kind),
          modelAlias: String(params.alias),
          source: 'Manual' as const,
          disabledUntil: (body as { disabledUntil?: string }).disabledUntil ?? null,
          hitAt: '2026-09-01T12:00:00Z',
          reason: (body as { reason?: string }).reason ?? 'manual hold',
          rawText: null,
          sourceSessionId: null,
          sourceTaskId: null,
        }
        snapshot = { ...snapshot, holds: [...snapshot.holds, hold] }
        return HttpResponse.json(hold)
      }),
      http.delete('/api/model-availability/:kind/:alias', ({ params }) => {
        deletes.push(`${params.kind}/${params.alias}`)
        snapshot = {
          ...snapshot,
          holds: snapshot.holds.filter(
            (h) => !(h.kind === params.kind && h.modelAlias === params.alias),
          ),
        }
        return new HttpResponse(null, { status: 204 })
      }),
    )

    renderWithProviders(<ModelAvailabilityPanel />)
    expect(await screen.findByText('weekly cap')).toBeInTheDocument()
    expect(screen.getByText('Manual')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Clear' })).toBeInTheDocument()

    await userEvent.click(screen.getByRole('button', { name: 'Hold' }))
    await waitFor(() => expect(puts.length).toBe(1))
    expect(puts[0].url).toContain('/api/model-availability/ClaudeCode/fable')

    await userEvent.click(screen.getAllByRole('button', { name: 'Clear' })[0])
    await waitFor(() => expect(deletes).toEqual(['ClaudeCode/fable']))
  })

  it('CARD-2437: Hold offers Codex gpt-6.3-astra and PUTs that alias', async () => {
    const puts: string[] = []
    server.use(
      http.get('/api/model-availability', () =>
        HttpResponse.json({ holds: [], available: ['gpt-6.3-astra'] } satisfies ModelAvailabilityDto),
      ),
      http.put('/api/model-availability/:kind/:alias', ({ params }) => {
        puts.push(`${params.kind}/${params.alias}`)
        return HttpResponse.json({
          id: 'hold-astra',
          kind: String(params.kind),
          modelAlias: String(params.alias),
          source: 'Manual',
          disabledUntil: null,
          hitAt: '2026-12-13T12:00:00Z',
          reason: 'manual hold',
          rawText: null,
          sourceSessionId: null,
          sourceTaskId: null,
        })
      }),
    )

    renderWithProviders(<ModelAvailabilityPanel />)
    expect(await screen.findByText('All models available.')).toBeInTheDocument()

    await userEvent.click(screen.getByRole('textbox', { name: 'Kind' }))
    await userEvent.click(await screen.findByRole('option', { hidden: true, name: 'Codex' }))
    await userEvent.click(screen.getByRole('textbox', { name: 'Alias' }))
    await userEvent.click(await screen.findByRole('option', { hidden: true, name: 'gpt-6.3-astra' }))
    await userEvent.click(screen.getByRole('button', { name: 'Hold' }))

    await waitFor(() => expect(puts).toEqual(['Codex/gpt-6.3-astra']))
  })
})

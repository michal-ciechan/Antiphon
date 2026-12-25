import { afterEach, describe, expect, it, vi } from 'vitest'
import { matchRoute, status, stubApi } from './stubApi'

describe('stubApi', () => {
  let restore: () => void = () => {}
  afterEach(() => restore())

  it('matches method, path and named segments', () => {
    expect(matchRoute('GET /api/runs/:id', 'GET', '/api/runs/a%20b')).toEqual({ id: 'a b' })
    expect(matchRoute('GET /api/runs/:id', 'POST', '/api/runs/1')).toBeNull()
    expect(matchRoute('GET /api/runs/:id', 'GET', '/api/runs/1/findings')).toBeNull()
  })

  it('answers from the routes, passes the body on, and restores fetch', async () => {
    const before = window.fetch
    restore = stubApi({
      'GET /api/a': { n: 1 },
      'POST /api/b/:id': ({ params, body }) => ({ id: params.id, body }),
      'GET /api/c': status(409, { title: 'Busy' }),
    })
    expect(await (await fetch('/api/a?x=1')).json()).toEqual({ n: 1 })
    expect(await (await fetch('/api/b/7', { method: 'POST', body: '{"k":2}' })).json()).toEqual({ id: '7', body: { k: 2 } })
    const busy = await fetch('/api/c')
    expect([busy.status, await busy.json()]).toEqual([409, { title: 'Busy' }])
    restore()
    expect(window.fetch).toBe(before)
  })

  it('answers 404 and names the missing key instead of reaching a server', async () => {
    const warn = vi.spyOn(console, 'warn').mockImplementation(() => {})
    restore = stubApi({})
    expect((await fetch('/api/missing')).status).toBe(404)
    expect(warn).toHaveBeenCalledWith(expect.stringContaining('GET /api/missing'))
    warn.mockRestore()
  })
})

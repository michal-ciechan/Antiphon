import { act, renderHook, waitFor } from '@testing-library/react'
import { HttpResponse, http } from 'msw'
import { beforeEach, expect, it } from 'vitest'
import { server } from '../test/mocks/server'
import { GRILL } from './grill/answers'
import { loadKept, useKeptAnswers, type AnswerStore, type Kept } from './keptAnswers'

interface Answer extends Kept { verdict: string }
const STORE: AnswerStore<Answer> = { name: 'test', key: 'test-answers' }
let file: Record<string, Answer>
let sent: Record<string, Answer>[]
beforeEach(() => {
  localStorage.clear()
  file = {}
  sent = []
  server.use(http.get('/__answers/test', () => HttpResponse.json({ file: '/answers/test.json', answers: file })),
    http.patch('/__answers/test', async ({ request }) => {
      const changes = (await request.json()) as Record<string, Answer>
      sent.push(changes)
      file = { ...file, ...changes }
      return HttpResponse.json({ file: '/answers/test.json', answers: file })
    }))
})

it('brings answers back from the file after the browser lost them', async () => {
  file = { a: { verdict: 'use', at: 5 } }
  const { result } = renderHook(() => useKeptAnswers(STORE))
  await waitFor(() => expect(result.current.answers).toEqual(file))
  expect(result.current.file).toBe('/answers/test.json')
})

it('sends what only this browser has, and takes the newest of each', async () => {
  localStorage.setItem('test-answers', JSON.stringify({ old: { verdict: 'use' }, a: { verdict: 'keep', at: 1 }, b: { verdict: 'change', at: 9 } }))
  file = { a: { verdict: 'use', at: 5 }, b: { verdict: 'use', at: 5 } }
  const { result } = renderHook(() => useKeptAnswers(STORE))
  await waitFor(() => expect(sent).toEqual([{ old: { verdict: 'use' }, b: { verdict: 'change', at: 9 } }]))
  expect(result.current.answers).toEqual({ old: { verdict: 'use' }, a: { verdict: 'use', at: 5 }, b: { verdict: 'change', at: 9 } })
})

it('does not lose the other answers when something empties this browser meanwhile', async () => {
  file = { a: { verdict: 'use', at: 5 } }
  const { result } = renderHook(() => useKeptAnswers(STORE))
  await waitFor(() => expect(result.current.answers).toEqual(file))
  localStorage.clear()
  act(() => result.current.save({ b: { verdict: 'keep' } }))
  expect(result.current.answers).toMatchObject({ a: { verdict: 'use' }, b: { verdict: 'keep' } })
  await waitFor(() => expect(sent.at(-1)).toMatchObject({ b: { verdict: 'keep' } }))
})

it('keeps the answer in the browser and says so when there is no server', async () => {
  server.use(http.all('/__answers/test', () => new HttpResponse(null, { status: 404 })))
  const { result } = renderHook(() => useKeptAnswers(STORE))
  act(() => result.current.save({ a: { verdict: 'use' } }))
  await waitFor(() => expect(result.current.file).toBeNull())
  expect(loadKept(STORE)).toMatchObject({ a: { verdict: 'use' } })
})

it('still reads grill answers saved before they had a file', () => {
  localStorage.setItem(GRILL.key, JSON.stringify({ picks: { list: 'B' } }))
  expect(loadKept(GRILL)).toEqual({ all: { picks: { list: 'B' }, replies: {}, notes: {} } })
})

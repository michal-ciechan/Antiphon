// @vitest-environment node
import { existsSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs'
import { createServer } from 'node:http'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { http, passthrough } from 'msw'
import { afterEach, beforeEach, expect, it } from 'vitest'
import { server as mocks } from '../src/test/mocks/server'
import { answersMiddleware } from './storybook-answers.mjs'

// CARD-2737: each answer is written and renamed over the last, and on an ext4 disk that other tasks' builds
// saturate the rename waits for the journal. Memory-backed /dev/shm takes them where it exists.
const scratch = process.platform === 'linux' && existsSync('/dev/shm') ? '/dev/shm' : tmpdir()

let folder, server, base
beforeEach(async () => {
  folder = mkdtempSync(join(scratch, 'storybook-answers-'))
  server = createServer(answersMiddleware(folder))
  await new Promise((resolve) => server.listen(0, '127.0.0.1', resolve))
  base = `http://127.0.0.1:${server.address().port}`
  mocks.use(http.all(`${base}/*`, () => passthrough()))
})
afterEach(async () => {
  await new Promise((resolve) => server.close(resolve))
  rmSync(folder, { recursive: true, force: true })
})

const patch = (name, body, type = 'application/json') =>
  fetch(`${base}/${name}`, { method: 'PATCH', headers: { 'Content-Type': type }, body: typeof body === 'string' ? body : JSON.stringify(body) })
const get = async (name) => (await (await fetch(`${base}/${name}`)).json()).answers

it('adds an answer and keeps the others, on disk', async () => {
  expect(await get('suggestions')).toEqual({})
  await Promise.all([patch('suggestions', { a: { verdict: 'use', at: 1 } }), patch('suggestions', { b: { verdict: 'keep', at: 1 } })])
  const both = { a: { verdict: 'use', at: 1 }, b: { verdict: 'keep', at: 1 } }
  expect(await get('suggestions')).toEqual(both)
  expect(JSON.parse(readFileSync(join(folder, 'suggestions.json'), 'utf8'))).toEqual(both)
})

it('does not let an older tab undo a newer answer', async () => {
  await patch('suggestions', { a: { verdict: 'change', at: 20 } })
  await patch('suggestions', { a: { verdict: 'use', at: 10 }, b: { verdict: 'use' } })
  expect(await get('suggestions')).toEqual({ a: { verdict: 'change', at: 20 }, b: { verdict: 'use' } })
})

it('refuses other names, forms and nonsense, and writes nothing', async () => {
  expect((await patch('..%2Fsecret', {})).status).toBe(404)
  expect((await patch('suggestions', { a: {} }, 'text/plain')).status).toBe(415)
  expect((await patch('suggestions', '[1]')).status).toBe(400)
  expect((await patch('suggestions', '{')).status).toBe(400)
  expect(existsSync(join(folder, 'suggestions.json'))).toBe(false)
})

it('says so when the file is damaged, and leaves it alone', async () => {
  const file = join(folder, 'suggestions.json')
  writeFileSync(file, '{ "a": ')
  expect((await patch('suggestions', { b: { at: 1 } })).status).toBe(500)
  expect(readFileSync(file, 'utf8')).toBe('{ "a": ')
})

import { mkdirSync, readFileSync, renameSync, writeFileSync } from 'node:fs'
import { homedir } from 'node:os'
import { join } from 'node:path'

/** Outside the checkout, so a reload, another browser, a restart, `git clean` and a new checkout all keep the answers. */
export const answersFolder = () => process.env.ANTIPHON_STORYBOOK_ANSWERS || join(homedir(), '.antiphon', 'storybook-answers')

const NAME = /^[a-z0-9-]{1,60}$/
const MAX_BYTES = 1_000_000

function read(file) {
  try {
    return JSON.parse(readFileSync(file, 'utf8'))
  } catch (error) {
    // A damaged file is reported, never overwritten.
    if (error.code === 'ENOENT') return {}
    throw error
  }
}

/**
 * `GET <name>` answers `{ file, answers }`. `PATCH <name>` with `{ id: { at, ... } }` stores those entries and keeps the rest; an entry
 * older than the stored one is skipped, so a page left open in another tab cannot undo a newer answer.
 */
export function answersMiddleware(folder = answersFolder()) {
  return async (req, res) => {
    const send = (status, body) => {
      res.statusCode = status
      res.setHeader('Content-Type', 'application/json')
      res.setHeader('Cache-Control', 'no-store')
      res.end(JSON.stringify(body))
    }
    const name = (req.url ?? '').split('?')[0].replace(/^\//, '')
    if (!NAME.test(name)) return send(404, { error: 'No such answers.' })
    const file = join(folder, `${name}.json`)
    try {
      if (req.method === 'GET') return send(200, { file, answers: read(file) })
      if (req.method !== 'PATCH') return send(405, { error: 'Use GET or PATCH.' })
      // A page on another site can post a plain form here, but not JSON.
      if (!/^application\/json\b/.test(req.headers['content-type'] ?? '')) return send(415, { error: 'Send JSON.' })
      const chunks = []
      let size = 0
      for await (const chunk of req) {
        size += chunk.length
        if (size > MAX_BYTES) return send(413, { error: 'Too much text.' })
        chunks.push(chunk)
      }
      let changes
      try {
        changes = JSON.parse(Buffer.concat(chunks).toString('utf8'))
      } catch {
        changes = null
      }
      if (!changes || typeof changes !== 'object' || Array.isArray(changes)) return send(400, { error: 'Send an object of answers.' })
      // Read, merge and write without waiting in between, so two requests cannot lose each other's answer.
      const answers = read(file)
      for (const [id, value] of Object.entries(changes)) {
        if ((value?.at ?? 0) >= (answers[id]?.at ?? 0)) answers[id] = value
      }
      mkdirSync(folder, { recursive: true })
      const next = `${file}.next`
      writeFileSync(next, `${JSON.stringify(answers, null, 2)}\n`)
      renameSync(next, file)
      return send(200, { file, answers })
    } catch (error) {
      return send(500, { error: `${file}: ${error.message}` })
    }
  }
}

/** Vite plugin for Storybook's dev server. A built Storybook has no server, so there the answers stay in the browser. */
export const storybookAnswers = () => ({
  name: 'antiphon-storybook-answers',
  configureServer(server) {
    server.middlewares.use('/__answers', answersMiddleware())
  },
})

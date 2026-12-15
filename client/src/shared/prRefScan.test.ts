// @vitest-environment node

import { readFileSync, readdirSync, statSync } from 'node:fs'
import path from 'node:path'
import { fileURLToPath } from 'node:url'
import { describe, expect, it } from 'vitest'

// GitHub #286: every repo#number on screen is the PrRef component (a link to the pull request); plain-text outputs use prLabel,
// prPlainText or prMarkdown. This fails on a reference assembled by hand: `{repo}#{n}`, `#{pr.number}` or `#${prNumber}`.
const src = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..')
const HAND_MADE = [/\}#\{/, /#\$\{[^}]*\b(prNumber|number|pr)\b/, /#\{[^}]*\b(prNumber|number)\b/]
// Not a reference on screen: a React key or a lower-cased lookup key, a toast (gone in seconds; no link to put in it), the helpers.
const ALLOWED_LINE = /key=|toLowerCase\(\)|notifications\.show\(/
const ALLOWED_FILE = /(\.test\.tsx?|\.stories\.tsx?)$|[\\/](stories|fake|mocks|test)[\\/]|shared[\\/](prLinks|cardIdentifier)\.ts$/

function sources(dir: string): string[] {
  return readdirSync(dir).flatMap((name) => {
    const full = path.join(dir, name)
    if (statSync(full).isDirectory()) return sources(full)
    return /\.(ts|tsx)$/.test(name) ? [full] : []
  })
}

describe('GH286 PR references', () => {
  it('GH286_no_screen_or_text_output_assembles_a_repo_number_reference_by_hand', () => {
    const found = sources(src)
      .filter((file) => !ALLOWED_FILE.test(file))
      .flatMap((file) =>
        readFileSync(file, 'utf8')
          .split('\n')
          .map((line, i) => ({ line, at: `${path.relative(src, file)}:${i + 1}` }))
          .filter(({ line }) => HAND_MADE.some((p) => p.test(line)) && !ALLOWED_LINE.test(line))
          .map(({ line, at }) => `${at}: ${line.trim()}`),
      )
    expect(found).toEqual([])
  })
})

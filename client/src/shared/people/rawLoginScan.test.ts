// @vitest-environment node

import { readFileSync, readdirSync, statSync } from 'node:fs'
import path from 'node:path'
import { fileURLToPath } from 'node:url'
import { describe, expect, it } from 'vitest'

// GitHub #289: a person in a table cell is a UserAvatar (or PersonChip), never their raw login: a cell that renders a login-like
// field as text (`{row.author}`, `@{x.login}`, `${x.actor}`) fails. Passing it as a prop (`login={row.author}`) is fine.
const src = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '../..')
const FIELDS = 'login|author|authorLogin|actor|assignee|assigneeLogin|ownerLogin|decidedBy|createdByLogin|userLogin|requestedBy|passedBy'
const RAW = [new RegExp(`(?<![=\\w])\\{\\s*[\\w.?!]*\\.(${FIELDS})\\s*\\}`), new RegExp(`\\$\\{\\s*[\\w.?!]*\\.(${FIELDS})\\s*\\}`)]
const ALLOWED_FILE = /(\.test\.tsx?|\.stories\.tsx?)$|[\\/](stories|fake|mocks|test)[\\/]/

function sources(dir: string): string[] {
  return readdirSync(dir).flatMap((name) => {
    const full = path.join(dir, name)
    if (statSync(full).isDirectory()) return sources(full)
    return name.endsWith('.tsx') ? [full] : []
  })
}

/** The text without its toasts (`notifications.show(...)`: gone in seconds, and a toast has no room for an avatar). */
function withoutToasts(text: string): string {
  let out = ''
  let at = 0
  for (let i = text.indexOf('notifications.show(', at); i >= 0; i = text.indexOf('notifications.show(', at)) {
    let depth = 0
    let j = i + 'notifications.show'.length
    for (; j < text.length; j++) {
      if (text[j] === '(') depth++
      else if (text[j] === ')' && --depth === 0) break
    }
    out += text.slice(at, i)
    at = j + 1
  }
  return out + text.slice(at)
}

/** Every `<Table.Td ...>...</Table.Td>` cell whose children render a login as text, with the line it starts on. */
function rawLoginsInCells(text: string): { line: number; cell: string }[] {
  const found: { line: number; cell: string }[] = []
  for (const m of text.matchAll(/<Table\.Td\b[^>]*>([\s\S]*?)<\/Table\.Td>/g)) {
    const cell = withoutToasts(m[1])
    if (RAW.some((p) => p.test(cell))) found.push({ line: text.slice(0, m.index).split('\n').length, cell: cell.trim().replace(/\s+/g, ' ') })
  }
  return found
}

describe('GH289 people in tables', () => {
  it('GH289_the_scan_catches_a_raw_login_and_lets_an_avatar_through', () => {
    expect(rawLoginsInCells('<Table.Td>{e.actor}</Table.Td>')).toHaveLength(1)
    expect(rawLoginsInCells('<Table.Td fz="xs">@{row.login} <Badge /></Table.Td>')).toHaveLength(1)
    expect(rawLoginsInCells('<Table.Td>{`by ${run.author}`}</Table.Td>')).toHaveLength(1)
    expect(rawLoginsInCells('<Table.Td><UserAvatar login={e.actor} size="xs" /></Table.Td>')).toEqual([])
    expect(rawLoginsInCells('<Table.Td>{row.rounds}</Table.Td>')).toEqual([])
    expect(rawLoginsInCells("<Table.Td><Button onClick={() => notifications.show({ message: `by ${p.login}` })} /></Table.Td>")).toEqual([])
  })

  it('GH289_no_table_cell_renders_a_raw_login', () => {
    const found = sources(src)
      .filter((file) => !ALLOWED_FILE.test(file))
      .flatMap((file) => rawLoginsInCells(readFileSync(file, 'utf8')).map(({ line, cell }) => `${path.relative(src, file)}:${line}: ${cell}`))
    expect(found).toEqual([])
  })
})

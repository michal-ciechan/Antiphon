// @vitest-environment node

import { readdirSync, readFileSync, statSync } from 'node:fs'
import { join, relative } from 'node:path'
import { fileURLToPath } from 'node:url'
import { describe, expect, it } from 'vitest'

/**
 * GitHub #289 (CARD-2517) acceptance: no table renders a raw login. Every component that draws a Mantine table shows people
 * through `UserAvatar` (or `PersonChip`, which is one), never as `@{row.login}` text or a `` `@${row.author}` `` child. A
 * tooltip label or a notification message may still spell the login out: those are names, not table text.
 */
const SRC = fileURLToPath(new URL('../..', import.meta.url))

/** `@{x.login}` / `@{x.authorLogin}` / `@{c.author}` as JSX text. */
const JSX_AT_LOGIN = /@\{[^}]*(?:[lL]ogin|[aA]uthor)[^}]*\}/
/** `` `...@${x.login}...` `` as a JSX child (not a `label=` or `message:` string). */
const TEMPLATE_AT_LOGIN = /`[^`]*@\$\{[^}]*(?:[lL]ogin|[aA]uthor)[^}]*\}/

function rawLoginLines(source: string): string[] {
  return source
    .split('\n')
    .filter((line) => JSX_AT_LOGIN.test(line) || (TEMPLATE_AT_LOGIN.test(line) && !/\blabel=|\bmessage:|\btitle=/.test(line)))
    .map((line) => line.trim())
}

function tsxFiles(dir: string): string[] {
  return readdirSync(dir).flatMap((name) => {
    const path = join(dir, name)
    if (statSync(path).isDirectory()) return name === 'node_modules' || name === 'stories' ? [] : tsxFiles(path)
    return name.endsWith('.tsx') && !name.endsWith('.test.tsx') && !name.endsWith('.stories.tsx') ? [path] : []
  })
}

describe('no raw login in tables', () => {
  it('the detector flags the shapes it is meant to catch and leaves names alone', () => {
    expect(rawLoginLines('<Table.Td>@{r.ownerLogin}</Table.Td>')).toHaveLength(1)
    expect(rawLoginLines('              {x ? `opened by @${run.subject.openedByLogin}` : null}')).toHaveLength(1)
    expect(rawLoginLines('<Text>@{c.author}</Text>')).toHaveLength(1)
    expect(rawLoginLines('label={`Opened by @${run.subject.openedByLogin}.`}')).toEqual([])
    expect(rawLoginLines('<UserAvatar login={r.ownerLogin} size="sm" />')).toEqual([])
  })

  it('no component that draws a table renders a raw login', () => {
    const tables = tsxFiles(join(SRC, 'features')).filter((file) => /<Table[\s.>]/.test(readFileSync(file, 'utf8')))
    expect(tables.length).toBeGreaterThan(10)
    const offenders = tables.flatMap((file) => rawLoginLines(readFileSync(file, 'utf8')).map((line) => `${relative(SRC, file)}: ${line}`))
    expect(offenders).toEqual([])
  })
})

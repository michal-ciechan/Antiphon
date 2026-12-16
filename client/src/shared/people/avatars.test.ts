// @vitest-environment node

import { readFileSync } from 'node:fs'
import path from 'node:path'
import { fileURLToPath } from 'node:url'
import { describe, expect, it } from 'vitest'
import { isServiceLogin as reviewIsServiceLogin } from '../../features/review/reviewFormat'
import { AVATAR_COLORS, AVATAR_ICONS, assignColors, defaultAlias, isServiceLogin, personStatus } from './avatars'
import serviceLoginCases from './serviceLoginCases.json'

const here = path.dirname(fileURLToPath(import.meta.url))

describe('GH289 avatar helpers', () => {
  it.each([
    ['Michal Ciechan', 'mciechan', 'MC'],
    ['Jean Paul Lemaire', 'jpl', 'JPL'],
    ['Ann Marie Van Der Berg', 'amvdb', 'AMV'],
    [null, 'svc-bot-reviewer', 'SBR'],
    [null, 'renovate[bot]', 'RE'],
    [null, '@alice', 'AL'],
    ['  ', 'bob', 'BO'],
    [null, 'x', 'X'],
    [null, 'first.last', 'FL'],
  ])('GH289_the_default_alias_of_%s_%s_is_%s (as the server)', (displayName, login, alias) => {
    expect(defaultAlias(displayName, login)).toBe(alias)
  })

  it('GH289_two_people_with_the_same_initials_get_different_colours', () => {
    const people = [
      { login: 'mchan', displayName: 'Mary Chan', shortAlias: null },
      { login: 'mcole', displayName: 'Mark Cole', shortAlias: null },
      { login: 'mcruz', displayName: 'Mia Cruz', shortAlias: null },
      { login: 'zed', displayName: null, shortAlias: 'MC' },
    ]
    const colors = assignColors(people)
    expect(new Set(['mchan', 'mcole', 'mcruz', 'zed'].map((l) => colors.get(l))).size).toBe(4)
    // Stable: the same people give the same colours in any order.
    expect(assignColors([...people].reverse())).toEqual(colors)
    expect(AVATAR_COLORS).toContain(colors.get('mchan'))
  })

  // CARD-2517 D-4: one rule, one case table; the server's PersonAvatars.IsServiceAccount test reads the same file.
  it.each(serviceLoginCases.cases.map((c) => [c.login, c.service] as const))('%j is a service login: %s', (login, expected) => {
    expect(isServiceLogin(login)).toBe(expected)
  })

  it('the review queue’s GitHub #287 code-owner rule is the avatar’s rule itself, not a copy', () => {
    expect(reviewIsServiceLogin).toBe(isServiceLogin)
  })

  it('GH289_status_text', () => {
    expect(personStatus(2, 3)).toEqual(['reviewing 2', '3 PRs waiting'])
    expect(personStatus(0, 1)).toEqual(['1 PR waiting'])
  })

  it('GH289_the_client_draws_every_icon_the_server_accepts_and_no_other', () => {
    const server = readFileSync(path.resolve(here, '../../../../server/Application/Services/PersonProfiles.cs'), 'utf8')
    const list = /Icons\s*=\s*\[([\s\S]*?)\];/.exec(server)?.[1] ?? ''
    const keys = [...list.matchAll(/"([a-z0-9-]+)"/g)].map((m) => m[1])
    expect(keys.length).toBeGreaterThan(20)
    expect(Object.keys(AVATAR_ICONS).sort()).toEqual([...keys].sort())
  })
})

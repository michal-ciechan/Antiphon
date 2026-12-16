// @vitest-environment node

import { readFileSync } from 'node:fs'
import path from 'node:path'
import { fileURLToPath } from 'node:url'
import { describe, expect, it } from 'vitest'
import { AVATAR_COLORS, AVATAR_ICONS, assignColors, defaultAlias, isServiceLogin, personStatus } from './avatars'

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

  it('GH289_service_logins_and_status_text', () => {
    expect(['renovate[bot]', 'svc-bot-reviewer', 'release-train', 'ci-delegate'].every(isServiceLogin)).toBe(true)
    expect(isServiceLogin('abbott')).toBe(false)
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

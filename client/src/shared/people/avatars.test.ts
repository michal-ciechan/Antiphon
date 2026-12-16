// @vitest-environment node

import { readdirSync, readFileSync } from 'node:fs'
import path from 'node:path'
import { fileURLToPath } from 'node:url'
import { describe, expect, it } from 'vitest'
import type { AvatarIconDto } from '../../api/people'
import { sourceFileError } from '../../features/people/avatarExport'
import { isServiceLogin as reviewIsServiceLogin } from '../../features/review/reviewFormat'
import {
  AVATAR_COLORS,
  assignColors,
  cropPreview,
  cropSquare,
  defaultAlias,
  fallbackIcon,
  filterIcons,
  isServiceLogin,
  loginHash,
  lookFor,
  personStatus,
  uploadSides,
} from './avatars'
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

  // CARD-2517 D-4: one rule, one case table; the server's PersonAvatars.IsServiceLogin test reads the same file.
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

})

const manifest = JSON.parse(readFileSync(path.resolve(here, '../../../../server/Application/Services/avatar-icons.json'), 'utf8')) as {
  source: string
  icons: AvatarIconDto[]
}
const icon = (key: string, name: string, tags: string[]): AvatarIconDto => ({ key, name, tags })

describe('GH290 avatar icons, fallback, look, search and crop', () => {
  it('GH290_every_icon_of_the_server_manifest_has_its_picture_and_the_licence_ships_beside_them', () => {
    const folder = path.resolve(here, '../../../public/avatars/icons')
    const files = readdirSync(folder)
    const pictures = files.filter((f) => f.endsWith('.svg')).map((f) => f.slice(0, -4)).sort()
    expect(pictures).toEqual(manifest.icons.map((i) => i.key).sort())
    expect(manifest.icons.length).toBeGreaterThanOrEqual(450)
    expect(manifest.source).toContain('MIT')
    const licence = readFileSync(path.join(folder, 'LICENSE.txt'), 'utf8')
    expect(licence).toContain('MIT License')
    expect(licence).toContain('Copyright (c) Microsoft Corporation.')
  })

  it.each([
    ['mchan', 3933361616],
    ['gina', 2237633880],
    ['Alice', 2267157479],
    ['renovate[bot]', 2380014134],
  ])('GH290_the_hash_of_%s_is_%d_as_the_server_computes_it', (login, hash) => {
    expect(loginHash(login)).toBe(hash)
    expect(fallbackIcon(login, manifest.icons)).toBe(manifest.icons[hash % manifest.icons.length].key)
  })

  it('GH290_the_look_is_the_picture_the_alias_or_the_icon_and_a_stranger_gets_the_fallback_or_the_robot', () => {
    const config = { style: 'Icon' as const, icons: [icon('robot', 'Robot', []), icon('cat', 'Cat', []), icon('owl', 'Owl', [])], serviceAccountIcon: 'robot' }
    const picture = lookFor('mchan', { shortAlias: 'MC', avatarIcon: 'cat', avatar: { kind: 'upload', icon: 'cat', url: '/api/people/mchan/avatar?v=1', source: 'upload' } }, config, 'red', 'Mary')
    expect([picture.kind, picture.imageUrl, picture.badge]).toEqual(['upload', '/api/people/mchan/avatar?v=1', false])
    const alias = lookFor('mchan', { shortAlias: 'MC', avatarIcon: null, avatar: { kind: 'alias', icon: null, url: null, source: 'alias' } }, config, 'red', null)
    expect([alias.kind, alias.alias, alias.imageUrl]).toEqual(['alias', 'MC', null])
    const chosen = lookFor('mchan', { shortAlias: null, avatarIcon: 'owl', avatar: { kind: 'icon', icon: 'owl', url: null, source: 'chosen' } }, { ...config, style: 'IconWithAlias' }, 'red', 'Mary Chan')
    expect([chosen.kind, chosen.icon, chosen.imageUrl, chosen.badge, chosen.alias]).toEqual(['icon', 'owl', '/avatars/icons/owl.svg', true, 'MC'])
    expect(lookFor('renovate[bot]', undefined, config, 'red', null).icon).toBe('robot')
    expect(lookFor('gina', undefined, config, 'red', null).icon).toBe(fallbackIcon('gina', config.icons))
    // Before the icon set loads, a stranger shows initials.
    expect(lookFor('gina', undefined, undefined, 'red', null)).toMatchObject({ kind: 'alias', alias: 'GI', imageUrl: null })
  })

  it('GH290_the_icon_search_matches_every_word_against_the_key_name_and_tags', () => {
    const icons = [icon('cat', 'Cat', ['animal', 'nature']), icon('teapot', 'Teapot', ['drink', 'tea']), icon('car', 'Automobile', ['vehicle'])]
    expect(filterIcons(icons, '').map((i) => i.key)).toEqual(['cat', 'teapot', 'car'])
    expect(filterIcons(icons, 'AUTO').map((i) => i.key)).toEqual(['car'])
    expect(filterIcons(icons, 'tea drink').map((i) => i.key)).toEqual(['teapot'])
    expect(filterIcons(icons, 'animal vehicle')).toEqual([])
    expect(filterIcons(manifest.icons, 'cat').length).toBeGreaterThan(0)
  })

  it('GH290_the_crop_keeps_the_largest_centred_square_then_zooms_and_moves_within_the_picture', () => {
    expect(cropSquare(400, 300, 1)).toEqual({ x: 50, y: 0, side: 300 })
    expect(cropSquare(400, 300, 1, 0, 1)).toEqual({ x: 0, y: 0, side: 300 })
    expect(cropSquare(400, 300, 2, 1, 1)).toEqual({ x: 250, y: 150, side: 150 })
    expect(cropSquare(300, 300, 3, 9, -2)).toEqual({ x: 200, y: 0, side: 100 })
    expect(cropPreview(400, 300, { x: 50, y: 0, side: 300 }, 150)).toEqual({ backgroundSize: '200px 150px', backgroundPosition: '-25px 0px' })
    expect(uploadSides(512)).toEqual([256, 192, 128, 96])
    expect(uploadSides(150)).toEqual([128, 96])
    expect(sourceFileError({ type: 'image/jpeg', size: 1000 })).toBeNull()
    expect(sourceFileError({ type: 'image/svg+xml', size: 1000 })).toMatch(/PNG, JPEG/)
    expect(sourceFileError({ type: 'image/png', size: 16 * 1024 * 1024 })).toMatch(/15 MB/)
  })
})

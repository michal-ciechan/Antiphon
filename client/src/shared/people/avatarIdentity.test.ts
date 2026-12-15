// @vitest-environment node

import { describe, expect, it } from 'vitest'
import { AVATAR_COLORS, assignAvatarColors, avatarAlias, defaultAlias, hashedAvatarColor, isServiceLogin } from './avatarIdentity'

/** GitHub #289 (CARD-2517): the avatar's alias, colour and service flag, without React. */
describe('avatar identity', () => {
  it.each([
    ['first-last', null, 'FL'],
    ['jpl', 'Jean Paul Lucas', 'JPL'],
    ['asmith', null, 'AS'],
    ['svc-bot-reviewer', null, 'BR'],
    ['renovate[bot]', null, 'RE'],
    ['a.b.c.d', null, 'ABC'],
    ['ł-ż', null, 'ŁŻ'],
    ['---', null, '?'],
  ])('initials for %s (%s) are %s', (login, displayName, expected) => {
    expect(defaultAlias(login, displayName)).toBe(expected)
  })

  it('a person’s own alias wins over initials', () => {
    expect(avatarAlias('first-last', 'First Last', 'ME')).toBe('ME')
    expect(avatarAlias('first-last', 'First Last', '  ')).toBe('FL')
  })

  it.each([
    ['dependabot[bot]', true],
    ['svc-bot-reviewer', true],
    ['antiphon-delegate', true],
    ['release-train', true],
    ['ci-bot', true],
    ['robot-arm', false],
    ['first-last', false],
    ['svcuser', false],
  ])('%s is a service account: %s', (login, expected) => {
    expect(isServiceLogin(login)).toBe(expected)
  })

  it('the hashed colour is stable and case-insensitive', () => {
    expect(hashedAvatarColor('Mike-Chen')).toBe(hashedAvatarColor('mike-chen'))
    expect(AVATAR_COLORS).toContain(hashedAvatarColor('mike-chen'))
  })

  it('two people with the same initials and the same hashed colour get different colours', () => {
    // Chosen so the hash alone collides: both are MC and both hash to the same palette slot.
    expect(defaultAlias('mary-cole')).toBe(defaultAlias('matt-cruz'))
    expect(hashedAvatarColor('mary-cole')).toBe(hashedAvatarColor('matt-cruz'))

    const colors = assignAvatarColors([{ login: 'matt-cruz' }, { login: 'mary-cole' }, { login: 'someone-else' }])
    expect(colors.get('mary-cole')).toBe(hashedAvatarColor('mary-cole'))
    expect(colors.get('matt-cruz')).not.toBe(colors.get('mary-cole'))
    expect(colors.get('someone-else')).toBe(hashedAvatarColor('someone-else'))
  })

  it('people whose own aliases differ keep their hashed colours even when initials would match', () => {
    const colors = assignAvatarColors([
      { login: 'mary-cole', shortAlias: 'MRY' },
      { login: 'matt-cruz', shortAlias: 'MT' },
    ])
    expect(colors.get('mary-cole')).toBe(hashedAvatarColor('mary-cole'))
    expect(colors.get('matt-cruz')).toBe(hashedAvatarColor('matt-cruz'))
  })
})
